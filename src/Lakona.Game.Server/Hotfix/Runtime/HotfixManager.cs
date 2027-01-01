using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace Lakona.Game.Server.Hotfix;

public sealed partial class HotfixManager
    : IHotfixManager,
      IHotfixVersionPublisher,
      IHotfixServiceProviderAccessor,
      IHotfixRuntimeAccessor,
      IDisposable,
      IAsyncDisposable
{
    private const string LoggerCategory = "Lakona.Game.Hotfix";

    private readonly IHotfixAssemblySource _source;
    private readonly IReadOnlyList<string> _hostAssemblyNames;
    private readonly HotfixApplicationContract? _application;
    private readonly IReadOnlyList<Type> _requiredServiceContracts;
    private readonly IServiceProvider? _rootServices;
    private readonly HotfixDiagnostics _diagnostics;
    private readonly IReadOnlyList<IHotfixRuntimePublicationParticipant> _publicationParticipants;
    private readonly Func<HotfixDispatchTable> _dispatchTableProvider;
    // A snapshot can outlive this manager. Never use the manager itself as its key.
    private readonly object _runtimeOwner = new();
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly List<Task> _retirementTasks = [];
    private readonly HotfixComponentLifecycle _components = new();
    private int _stopping;
    private Task? _shutdown;
    private long _nextVersion;
    private HotfixPublicationState _publication = HotfixPublicationState.Empty;

    internal HotfixManager(HotfixApplicationContract application, IHotfixAssemblySource source, IServiceProvider rootServices)
        : this(source, application.HostAssemblyNames, rootServices: rootServices)
    {
        _application = application;
    }

    public HotfixManager(
        IHotfixAssemblySource source,
        IEnumerable<string>? hostAssemblyNames = null,
        IEnumerable<Type>? requiredServiceContracts = null,
        IServiceProvider? rootServices = null,
        IEnumerable<IHotfixRuntimePublicationParticipant>? participants = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _rootServices = rootServices;
        _diagnostics = new(rootServices?.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory), GetBuildTag);
        _hostAssemblyNames = (hostAssemblyNames ?? Array.Empty<string>())
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _requiredServiceContracts = (requiredServiceContracts ?? Array.Empty<Type>())
            .Distinct()
            .ToArray();
        _publicationParticipants = (participants
                ?? rootServices?.GetServices<IHotfixRuntimePublicationParticipant>()
                ?? Array.Empty<IHotfixRuntimePublicationParticipant>())
            .ToArray();
        _dispatchTableProvider = () => Volatile.Read(ref _publication).DispatchTable;
    }

    public event EventHandler<HotfixReloadResult>? Reloaded;

    public bool SupportsVersionActivation(string hotfixRoot) =>
        _source is VersionPointerHotfixAssemblySource pointer && pointer.Uses(hotfixRoot);

    public HotfixSnapshot Current => Volatile.Read(ref _publication).Snapshot;

    IServiceProvider IHotfixServiceProviderAccessor.Current =>
        ResolveCurrentRuntime().Services;

    HotfixRuntimeSnapshot IHotfixRuntimeAccessor.Current => ResolveCurrentRuntime();

    HotfixRuntimeSnapshotLease IHotfixRuntimeAccessor.AcquireCurrent()
    {
        for (var parent = HotfixDispatchRuntimeScope.Current; parent is not null; parent = parent.Previous)
        {
            // A selected parent can exit before lease admission. Continue through
            // the inherited chain before falling back to the published generation.
            if (parent.TryGetSnapshot(out var pinned) && pinned.BelongsTo(_runtimeOwner) &&
                pinned.TryAcquireLease(parent) is { } nested)
                return nested;
        }

        while (true)
        {
            var snapshot = Volatile.Read(ref _publication).Runtime;
            try
            {
                return snapshot.AcquireLease();
            }
            catch (ObjectDisposedException) when (!ReferenceEquals(snapshot, Volatile.Read(ref _publication).Runtime))
            {
            }
        }
    }

    private HotfixRuntimeSnapshot ResolveCurrentRuntime()
    {
        for (var parent = HotfixDispatchRuntimeScope.Current; parent is not null; parent = parent.Previous)
        {
            if (parent.TryGetSnapshot(out var pinned) && pinned.BelongsTo(_runtimeOwner)) return pinned;
        }
        return Volatile.Read(ref _publication).Runtime;
    }

    public async ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default)
    {
        return await ValidateAsync(_source, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<HotfixReloadResult> ValidateAsync(
        IHotfixAssemblySource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _shutdown) is not null, this);

        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _shutdown) is not null, this);
            return await LoadCoreAsync(source, publish: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default) =>
        ReloadAsync(null, cancellationToken);

    ValueTask<HotfixReloadResult> IHotfixVersionPublisher.ReloadVersionAsync(
        HotfixVersionTransition transition, CancellationToken token) => ReloadAsync(transition, token);

    private async ValueTask<HotfixReloadResult> ReloadAsync(
        HotfixVersionTransition? transition, CancellationToken cancellationToken)
    {
        ThrowIfStopping();
        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfStopping();
            if (transition is null)
                return await ReloadCoreAsync(null, cancellationToken).ConfigureAwait(false);

            var previous = Volatile.Read(ref _publication).Runtime;
            return await transition.ExecuteAsync(
                token => ReloadCoreAsync(transition.Version, token),
                () => !ReferenceEquals(previous, Volatile.Read(ref _publication).Runtime),
                cancellationToken).ConfigureAwait(false);
        }
        finally { _reloadLock.Release(); }
    }

    private void ThrowIfStopping()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _stopping) != 0, this);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _shutdown) is not null, this);
    }

    private async ValueTask<HotfixReloadResult> ReloadCoreAsync(string? expectedVersion, CancellationToken token)
    {
        var result = await LoadCoreAsync(_source, publish: true, token, expectedVersion).ConfigureAwait(false);
        if (result.Succeeded) result = NotifyReloaded(result);
        _diagnostics.Reload(result);
        return result;
    }

    private async ValueTask<HotfixReloadResult> LoadCoreAsync(
        IHotfixAssemblySource source,
        bool publish,
        CancellationToken cancellationToken,
        string? expectedVersion = null)
    {
        HotfixRuntimeSnapshot? candidate = null;
        HotfixAssemblySourceResult? resolved = null;
        HotfixAssemblyLoadContext? pendingContext = null;
        IServiceProvider? hotfixProvider = null;
        HotfixDispatchTable? pendingTable = null;
        var cleanupFailures = new List<Exception>();
        var dependencyWarnings = new List<string>();
        async ValueTask CleanupCandidateAsync()
        {
            if (candidate is not null) return;
            var tableToDispose = pendingTable;
            var providerToDispose = hotfixProvider;
            var contextToUnload = pendingContext;
            pendingTable = null;
            hotfixProvider = null;
            pendingContext = null;
            var failures = await HotfixResourceCleanup.RunAsync(tableToDispose, providerToDispose, contextToUnload).ConfigureAwait(false);
            cleanupFailures.AddRange(failures);
            _diagnostics.Cleanup(failures, "candidate", resolved?.Version, resolved?.AssemblyPath);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var initial = publish && ReferenceEquals(source, _source)
                ? _rootServices?.GetService<HotfixComponentRegistration>()?.TakeInitialGeneration()
                : null;
            pendingContext = initial?.Context;
            resolved = initial?.Source ?? await source.ResolveAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (expectedVersion is not null && !StringComparer.Ordinal.Equals(expectedVersion, resolved.Version))
                throw new InvalidOperationException($"Hotfix source resolved '{resolved.Version}' during activation of '{expectedVersion}'.");
            if (initial is null && !File.Exists(resolved.AssemblyPath))
            {
                throw new FileNotFoundException("Hotfix assembly was not found.", resolved.AssemblyPath);
            }

            pendingContext ??= new HotfixAssemblyLoadContext(resolved.AssemblyPath, _hostAssemblyNames);
            var assembly = initial?.Binding.Manifest.Assembly ?? pendingContext.LoadMainAssemblyFromBytes(resolved.AssemblyPath);
            // A custom manager may impose requirements beyond those of the prepared App.
            var binding = initial is not null && initial.Binding.Application == _application && _requiredServiceContracts.Count == 0
                ? initial.Binding
                : new HotfixContractBinding(assembly, _application, pendingContext,
                    _rootServices?.GetService<NodeRoleCatalog>()?.LocalRoles
                        ?? _rootServices?.GetService<LakonaGameRuntimeOptions>()?.Node.Roles,
                    _rootServices?.GetService<ComponentStateRegistration>(), _requiredServiceContracts);
            var scan = binding.Behaviors.Activate();

            cancellationToken.ThrowIfCancellationRequested();

            var actorHosts = HotfixRuntimeComposition.CreateActorHostDescriptors(scan, resolved.Version);
            var tableVersion = publish ? Interlocked.Increment(ref _nextVersion) : Current.DispatchTableVersion;
            var table = HotfixRuntimeComposition.CreateDispatchTable(scan, tableVersion, _rootServices);
            pendingTable = table;
            table.ValidateMethodShapes();
            hotfixProvider = HotfixRuntimeComposition.BuildProvider(scan.StartupServices, binding.Manifest,
                binding.Components, table.ModuleTypes, _rootServices, dependencyWarnings);
            table.ValidateModuleActivation(hotfixProvider);
            table.ValidateTypedDispatchDelegates();
            var snapshot = new HotfixSnapshot(
                resolved.Version,
                resolved.AssemblyPath,
                DateTimeOffset.UtcNow,
                tableVersion,
                table.MethodKeys,
                HotfixReloadStatus.Succeeded,
                null,
                null,
                actorHosts);

            candidate = new HotfixRuntimeSnapshot(
                new HotfixServiceInvoker(table),
                hotfixProvider,
                table,
                hotfixProvider,
                assembly,
                pendingContext,
                resolved.Version,
                resolved.AssemblyPath,
                ownsRuntimeResources: true,
                onRetired: null,
                actorStartups: scan.ActorStartups,
                actorPlacements: scan.ActorPlacements);
            // Both validation and publication hand the same lease-owning
            // runtime to participants. Only it can release these resources.
            pendingTable = null;
            hotfixProvider = null;
            pendingContext = null;
            if (!publish)
            {
                try
                {
                    candidate.BindOwner(_runtimeOwner);
                    await ValidatePublicationCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    cleanupFailures.AddRange(await RetireCandidateAsync(candidate).ConfigureAwait(false));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (cleanupFailures.Count != 0)
                    throw new InvalidOperationException("Hotfix candidate validation cleanup failed; inspect cleanup diagnostics and fix Dispose/DisposeAsync before retrying.");
                var status = dependencyWarnings.Count == 0 ? HotfixReloadStatus.Succeeded : HotfixReloadStatus.SucceededWithWarnings;
                return new HotfixReloadResult(status, snapshot.WithReloadStatus(status), resolved.Version, resolved.AssemblyPath, dependencyWarnings);
            }

            return await PublishCandidateAsync(
                candidate,
                snapshot,
                cancellationToken,
                resolved.Version,
                resolved.AssemblyPath,
                dependencyWarnings).ConfigureAwait(false);
        }
        catch (Exception error) when (candidate is not null && ReferenceEquals(candidate, Volatile.Read(ref _publication).Runtime))
        {
            // A visible runtime is authoritative even if a subsequent observer
            // or cleanup step fails. It must never enter the rejection path.
            var published = Volatile.Read(ref _publication);
            var warning = published.Snapshot.WithReloadStatus(HotfixReloadStatus.SucceededWithWarnings);
            Volatile.Write(ref _publication, published.WithSnapshot(warning));
            return new HotfixReloadResult(HotfixReloadStatus.SucceededWithWarnings, warning,
                resolved?.Version, resolved?.AssemblyPath,
                [.. dependencyWarnings, $"Hotfix post-publication cleanup failed: {error.GetType().Name}: {HotfixDiagnostics.Message(error)}"]);
        }
        catch (OperationCanceledException cancellationException)
        {
            await CleanupCandidateAsync().ConfigureAwait(false);
            if (cleanupFailures.Count != 0)
                throw new AggregateException("Hotfix candidate cancellation and cleanup failed.", [cancellationException, .. cleanupFailures]);
            throw;
        }
        catch (Exception ex)
        {
            await CleanupCandidateAsync().ConfigureAwait(false);

            return RejectCandidate(
                ex,
                resolved?.Version,
                resolved?.AssemblyPath,
                [HotfixDiagnostics.Message(ex), .. dependencyWarnings, .. cleanupFailures.Select(static failure => HotfixDiagnostics.Message(failure))],
                recordAttempt: publish);
        }
    }

    private HotfixReloadResult RejectCandidate(
        Exception failure,
        string? requestedVersion,
        string? requestedPath,
        IReadOnlyList<string> diagnostics,
        bool recordAttempt)
    {
        // Keep the exact serving generation and lease owner. Validation builds a
        // result for its caller only, while reload also publishes attempt metadata.
        var publication = Volatile.Read(ref _publication);
        var snapshot = publication.Snapshot.WithReloadStatus(HotfixReloadStatus.Failed, failure);
        if (recordAttempt)
            Volatile.Write(ref _publication, publication.WithSnapshot(snapshot));
        return new HotfixReloadResult(HotfixReloadStatus.Failed, snapshot, requestedVersion, requestedPath,
            diagnostics, snapshot.LastFailureMessage, snapshot.LastFailureExceptionType);
    }

    private HotfixReloadResult NotifyReloaded(HotfixReloadResult result)
    {
        var handlers = Reloaded;
        if (handlers is null)
            return result;

        List<string>? warnings = null;
        foreach (EventHandler<HotfixReloadResult> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, result);
            }
            catch (Exception exception)
            {
                // Publication is complete; even observer cancellation cannot undo it.
                warnings ??= [];
                warnings.Add($"Hotfix Reloaded observer {handler.Method.DeclaringType?.FullName}.{handler.Method.Name} failed: {exception.GetType().FullName}: {HotfixDiagnostics.Message(exception)}");
            }
        }

        if (warnings is null)
            return result;

        var snapshot = result.Current.WithReloadStatus(HotfixReloadStatus.SucceededWithWarnings);
        var publication = Volatile.Read(ref _publication);
        Volatile.Write(ref _publication, publication.WithSnapshot(snapshot));
        return new HotfixReloadResult(
            HotfixReloadStatus.SucceededWithWarnings,
            snapshot,
            result.RequestedVersion,
            result.RequestedPath,
            [.. result.Diagnostics, .. warnings]);
    }

    internal async Task BeginStoppingAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);
        await _reloadLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _reloadLock.Release();
    }

    public ValueTask DisposeAsync() => StopAsync(CancellationToken.None);

    internal ValueTask StopAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _shutdown) is { } stopping) return JoinShutdown(stopping);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _shutdown, completion.Task, null) is { } concurrent)
            return JoinShutdown(concurrent);

        // Publish the join point before invoking any callback. Only the first
        // caller supplies the component stop budget; all owners await cleanup.
        _ = CompleteShutdownAsync(completion, cancellationToken);
        return new ValueTask(completion.Task);
    }

    private static ValueTask JoinShutdown(Task shutdown) =>
        shutdown.IsCompleted ? default : new ValueTask(shutdown);

    private async Task CompleteShutdownAsync(TaskCompletionSource completion, CancellationToken cancellationToken)
    {
        try
        {
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
            completion.SetResult();
        }
        catch (OperationCanceledException canceled) { completion.SetCanceled(canceled.CancellationToken); }
        catch (Exception failure) { completion.SetException(failure); }
        finally
        {
            // Do not retain generation exceptions through the manager. Concurrent
            // waiters already own the original task. Later disposal is idempotent.
            Volatile.Write(ref _shutdown, Task.CompletedTask);
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        await _reloadLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            HotfixDispatch.RemoveProvider(_dispatchTableProvider);
            var publication = Interlocked.Exchange(ref _publication, HotfixPublicationState.Empty);
            Reloaded = null;
            try
            {
                if (!ReferenceEquals(publication.Runtime, HotfixPublicationState.Empty.Runtime))
                {
                    publication.Runtime.Retire(async () =>
                    {
                        // Old generations also share State. Wait for their existing leases
                        // before the latest implementation closes that State's resources.
                        await Task.WhenAll(_retirementTasks).ConfigureAwait(false);
                        var stopFailures = await _components.StopAsync(publication.Runtime, cancellationToken).ConfigureAwait(false);
                        if (stopFailures.Count != 0) throw new AggregateException("Component shutdown failed.", stopFailures);
                    });
                    var failures = await ObserveAndLogRetirementAsync(
                            publication.Runtime,
                            "shutdown",
                            publication.Snapshot.Version,
                            publication.Snapshot.SourcePath)
                        .ConfigureAwait(false);
                    if (failures.Count != 0)
                    {
                        throw new AggregateException(
                            "Hotfix runtime retirement cleanup failed.",
                            failures);
                    }
                }
            }
            finally
            {
                await Task.WhenAll(_retirementTasks).ConfigureAwait(false);
                _retirementTasks.Clear();
            }
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private string GetBuildTag()
    {
        return _application?.BuildTag ?? HotfixBuildTag.Get(Assembly.GetEntryAssembly() ?? typeof(HotfixManager).Assembly);
    }

    private async ValueTask<IReadOnlyList<Exception>> RetireCandidateAsync(HotfixRuntimeSnapshot runtime)
    {
        runtime.Retire();
        return await ObserveAndLogRetirementAsync(
            runtime,
            "candidate",
            runtime.SourceVersion,
            runtime.SourcePath).ConfigureAwait(false);
    }

    // Shutdown only joins this operation. Keeping a Task with an exception
    // list as its result would root retired Hotfix assemblies until another reload.
    private async Task ObserveDeferredRetirementAsync(HotfixPublicationState previous)
    {
        await ObserveAndLogRetirementAsync(
            previous.Runtime, "retired", previous.Snapshot.Version, previous.Snapshot.SourcePath)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<Exception>> ObserveAndLogRetirementAsync(
        HotfixRuntimeSnapshot runtime,
        string phase,
        string? version,
        string? sourcePath)
    {
        var failures = await runtime.RetirementCompletion.ConfigureAwait(false);
        _diagnostics.Cleanup(failures, phase, version, sourcePath);
        return failures;
    }
}
