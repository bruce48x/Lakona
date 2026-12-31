using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Reflection;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Observability;

namespace Lakona.Game.Server.Hotfix;

public sealed class HotfixManager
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
    private readonly ILogger? _logger;
    private readonly IReadOnlyList<IHotfixRuntimePublicationParticipant> _publicationParticipants;
    private readonly Func<HotfixDispatchTable> _dispatchTableProvider;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private readonly List<Task> _retirementTasks = [];
    private readonly HotfixComponentLifecycle _components = new();
    private int _stopping;
    private int _disposeState;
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
        _logger = rootServices?.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);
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
        HotfixDispatchRuntimeScope.CurrentServices ?? Volatile.Read(ref _publication).Runtime.Services;

    HotfixRuntimeSnapshot IHotfixRuntimeAccessor.Current => ResolveCurrentRuntime();

    HotfixRuntimeSnapshotLease IHotfixRuntimeAccessor.AcquireCurrent()
    {
        for (var parent = HotfixDispatchRuntimeScope.Current; parent is not null; parent = parent.Previous)
        {
            // A selected parent can exit before lease admission. Continue through
            // the inherited chain before falling back to the published generation.
            if (parent.TryGetSnapshot(out var pinned) && pinned.TryAcquireLease(parent) is { } nested)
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
        return HotfixDispatchRuntimeScope.CurrentSnapshot ?? Volatile.Read(ref _publication).Runtime;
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);

        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
    }

    private async ValueTask<HotfixReloadResult> ReloadCoreAsync(string? expectedVersion, CancellationToken token)
    {
        var result = await LoadCoreAsync(_source, publish: true, token, expectedVersion).ConfigureAwait(false);
        if (result.Succeeded) result = NotifyReloaded(result);
        DiagnosticSink.Write(() => LogReloadResult(result));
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
            var tableToDispose = pendingTable;
            var providerToDispose = hotfixProvider;
            var contextToUnload = pendingContext;
            pendingTable = null;
            hotfixProvider = null;
            pendingContext = null;
            var failures = await HotfixResourceCleanup.RunAsync(tableToDispose, providerToDispose, contextToUnload).ConfigureAwait(false);
            cleanupFailures.AddRange(failures);
            LogResourceCleanupResult(failures, "candidate", resolved?.Version, resolved?.AssemblyPath);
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

            if (!publish)
            {
                var candidateRuntime = new HotfixRuntimeSnapshot(
                    new HotfixServiceInvoker(table),
                    hotfixProvider,
                    table,
                    hotfixProvider,
                    assembly,
                    pendingContext,
                    resolved.Version,
                    resolved.AssemblyPath,
                    ownsRuntimeResources: false,
                    onRetired: null,
                    actorStartups: scan.ActorStartups,
                    actorPlacements: scan.ActorPlacements);
                await ValidatePublicationCandidateAsync(
                    candidateRuntime,
                    cancellationToken).ConfigureAwait(false);
                await CleanupCandidateAsync().ConfigureAwait(false);
                if (cleanupFailures.Count != 0)
                    throw new InvalidOperationException("Hotfix candidate validation cleanup failed; inspect cleanup diagnostics and fix Dispose/DisposeAsync before retrying.");
                var status = dependencyWarnings.Count == 0 ? HotfixReloadStatus.Succeeded : HotfixReloadStatus.SucceededWithWarnings;
                return new HotfixReloadResult(status, snapshot.WithReloadStatus(status), resolved.Version, resolved.AssemblyPath, dependencyWarnings);
            }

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
            pendingTable = null;
            // Ownership transfers to the runtime before publication, including its failure paths.
            hotfixProvider = null;
            pendingContext = null;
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
                [.. dependencyWarnings, $"Hotfix post-publication cleanup failed: {error.GetType().Name}: {error.Message}"]);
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
                [ex.Message, .. dependencyWarnings, .. cleanupFailures.Select(static failure => failure.Message)],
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
                warnings.Add($"Hotfix Reloaded observer {handler.Method.DeclaringType?.FullName}.{handler.Method.Name} failed: {exception.GetType().FullName}: {exception.Message}");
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

    private async ValueTask ValidatePublicationCandidateAsync(
        HotfixRuntimeSnapshot candidate,
        CancellationToken cancellationToken)
    {
        _components.Validate(candidate);
        _rootServices?.GetService<Sessions.GameSessionLifecycleBindings>()?.Validate(candidate.DispatchTable?.SessionLifecycleIdentities ?? []);
        var previous = Volatile.Read(ref _publication).Runtime;
        foreach (var participant in _publicationParticipants)
        {
            await participant.ValidateAsync(
                previous,
                candidate,
                cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<HotfixReloadResult> PublishCandidateAsync(
        HotfixRuntimeSnapshot runtimeSnapshot,
        HotfixSnapshot snapshot,
        CancellationToken cancellationToken,
        string? requestedVersion = null,
        string? requestedPath = null,
        IReadOnlyList<string>? dependencyWarnings = null)
    {
        ArgumentNullException.ThrowIfNull(runtimeSnapshot);
        ArgumentNullException.ThrowIfNull(snapshot);
        var rollbackTimeout = LakonaNodeLifecycle.ValidateShutdownTimeout(
            _rootServices?.GetService<IOptions<HostOptions>>()?.Value.ShutdownTimeout ?? TimeSpan.FromSeconds(30));
        var previousPublication = Volatile.Read(ref _publication);
        var transactions = new List<IHotfixRuntimePublicationTransaction>(_publicationParticipants.Count);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ValidatePublicationCandidateAsync(runtimeSnapshot, cancellationToken).ConfigureAwait(false);
            foreach (var participant in _publicationParticipants)
            {
                transactions.Add(await participant.PrepareAsync(
                    previousPublication.Runtime,
                    runtimeSnapshot,
                    cancellationToken).ConfigureAwait(false));
            }

            using (runtimeSnapshot.AcquireLease())
            {
                await _components.StartAsync(runtimeSnapshot, _rootServices, cancellationToken).ConfigureAwait(false);
                foreach (var transaction in transactions)
                {
                    await transaction.ActivateAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var nextPublication = new HotfixPublicationState(
                snapshot,
                runtimeSnapshot,
                runtimeSnapshot.DispatchTable ?? previousPublication.DispatchTable);
            void Publish()
            {
                HotfixDispatch.ReplaceProvider(_dispatchTableProvider);
                Volatile.Write(ref _publication, nextPublication);
            }
            if (_rootServices?.GetService<Sessions.GameSessionLifecycleBindings>() is { } sessionBindings)
                sessionBindings.Publish(runtimeSnapshot.DispatchTable?.SessionLifecycleIdentities ?? [], Publish);
            else
                Publish();
            _components.Commit();
        }
        catch (OperationCanceledException cancellationException)
        {
            IReadOnlyList<Exception> rollbackFailures;
            using (runtimeSnapshot.AcquireLease())
            {
                rollbackFailures = await RollbackPublicationTransactionsAsync(transactions).ConfigureAwait(false);
                rollbackFailures = [.. rollbackFailures, .. await RollbackComponentsAsync(runtimeSnapshot, rollbackTimeout).ConfigureAwait(false)];
            }
            var disposalFailures = await DisposePublicationTransactionsAsync(
                transactions,
                "cancellation").ConfigureAwait(false);
            var resourceFailures = await RetireCandidateAsync(runtimeSnapshot).ConfigureAwait(false);
            var cleanupExceptions = rollbackFailures
                .Concat(disposalFailures.Select(static failure => failure.Exception))
                .Concat(resourceFailures)
                .ToArray();
            if (cleanupExceptions.Length != 0)
            {
                throw new AggregateException(
                    "Hotfix publication cancellation cleanup failed.",
                    [cancellationException, .. cleanupExceptions]);
            }
            throw;
        }
        catch (Exception ex)
        {
            IReadOnlyList<Exception> rollbackFailures;
            using (runtimeSnapshot.AcquireLease())
            {
                rollbackFailures = await RollbackPublicationTransactionsAsync(transactions).ConfigureAwait(false);
                rollbackFailures = [.. rollbackFailures, .. await RollbackComponentsAsync(runtimeSnapshot, rollbackTimeout).ConfigureAwait(false)];
            }
            var disposalFailures = await DisposePublicationTransactionsAsync(
                transactions,
                "rollback").ConfigureAwait(false);
            var resourceFailures = await RetireCandidateAsync(runtimeSnapshot).ConfigureAwait(false);
            var cleanupExceptions = rollbackFailures
                .Concat(disposalFailures.Select(static failure => failure.Exception))
                .Concat(resourceFailures)
                .ToArray();
            var failure = cleanupExceptions.Length == 0
                ? ex
                : new AggregateException("Hotfix publication and cleanup failed.", [ex, .. cleanupExceptions]);
            return RejectCandidate(
                failure,
                requestedVersion ?? snapshot.Version,
                requestedPath ?? snapshot.SourcePath,
                [
                    ex.Message,
                    .. rollbackFailures.Select(static item => item.Message),
                    .. disposalFailures.Select(static item => item.Diagnostic),
                    .. resourceFailures.Select(static item => item.Message)
                ],
                recordAttempt: true);
        }

        var cleanupFailures = new List<PublicationCleanupFailure>();
        cleanupFailures.AddRange(await CommitPublicationTransactionsAsync(transactions).ConfigureAwait(false));
        cleanupFailures.AddRange(await DisposePublicationTransactionsAsync(
            transactions,
            "published").ConfigureAwait(false));

        _retirementTasks.RemoveAll(static task => task.IsCompletedSuccessfully);
        if (!ReferenceEquals(previousPublication.Runtime, HotfixPublicationState.Empty.Runtime))
        {
            previousPublication.Runtime.Retire();
            if (previousPublication.Runtime.RetirementCompletion.IsCompletedSuccessfully)
            {
                var failures = await ObserveAndLogRetirementAsync(
                        previousPublication.Runtime,
                        "retired",
                        previousPublication.Snapshot.Version,
                        previousPublication.Snapshot.SourcePath)
                    .ConfigureAwait(false);
                cleanupFailures.AddRange(failures.Select(static failure =>
                    new PublicationCleanupFailure("published", "retirement", "previous runtime", failure)));
            }
            else
            {
                // Existing calls may still hold leases. Do not delay publication for their retirement.
                _retirementTasks.Add(ObserveAndLogRetirementAsync(
                    previousPublication.Runtime,
                    "retired",
                    previousPublication.Snapshot.Version,
                    previousPublication.Snapshot.SourcePath));
            }
        }

        var status = cleanupFailures.Count == 0 && (dependencyWarnings?.Count ?? 0) == 0
            ? HotfixReloadStatus.Succeeded
            : HotfixReloadStatus.SucceededWithWarnings;
        var currentSnapshot = status == HotfixReloadStatus.Succeeded
            ? snapshot
            : snapshot.WithReloadStatus(status);
        if (status == HotfixReloadStatus.SucceededWithWarnings)
        {
            var publication = Volatile.Read(ref _publication);
            Volatile.Write(ref _publication, publication.WithSnapshot(currentSnapshot));
        }

        return new HotfixReloadResult(
            status,
            currentSnapshot,
            requestedVersion ?? snapshot.Version,
            requestedPath ?? snapshot.SourcePath,
            [.. (dependencyWarnings ?? []), .. cleanupFailures.Select(static failure => failure.Diagnostic)]);
    }

    internal async Task BeginStoppingAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);
        await _reloadLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _reloadLock.Release();
    }

    private async ValueTask<IReadOnlyList<Exception>> RollbackComponentsAsync(HotfixRuntimeSnapshot runtime, TimeSpan timeout)
    {
        using var rollback = new CancellationTokenSource(timeout);
        return await _components.RollbackAsync(runtime, rollback.Token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => StopAsync(CancellationToken.None);

    internal async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        await _reloadLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var publication = Interlocked.Exchange(ref _publication, HotfixPublicationState.Empty);
            HotfixDispatch.RemoveProvider(_dispatchTableProvider);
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

    private async ValueTask<IReadOnlyList<Exception>> RollbackPublicationTransactionsAsync(
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions)
    {
        var failures = new List<Exception>();
        for (var index = transactions.Count - 1; index >= 0; index--)
        {
            try
            {
                await transactions[index].RollbackAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
                _logger?.LogError(exception, "Hotfix publication rollback failed.");
            }
        }
        return failures;
    }

    private async ValueTask<IReadOnlyList<PublicationCleanupFailure>> DisposePublicationTransactionsAsync(
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions,
        string phase)
    {
        var failures = new List<PublicationCleanupFailure>();
        for (var index = transactions.Count - 1; index >= 0; index--)
        {
            var transaction = transactions[index];
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var failure = new PublicationCleanupFailure(
                    phase,
                    "disposal",
                    transaction.GetType().FullName ?? transaction.GetType().Name,
                    exception);
                failures.Add(failure);
                _logger?.LogError(
                    exception,
                    "Hotfix publication transaction {TransactionType} disposal failed during {PublicationPhase} cleanup.",
                    failure.TransactionType,
                    phase);
            }
        }

        return failures;
    }

    private async ValueTask<IReadOnlyList<PublicationCleanupFailure>> CommitPublicationTransactionsAsync(
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions)
    {
        var failures = new List<PublicationCleanupFailure>();
        foreach (var transaction in transactions)
        {
            try
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var failure = new PublicationCleanupFailure(
                    "published",
                    "commit",
                    transaction.GetType().FullName ?? transaction.GetType().Name,
                    exception);
                failures.Add(failure);
                _logger?.LogError(
                    exception,
                    "Hotfix publication transaction {TransactionType} commit failed during published cleanup.",
                    failure.TransactionType);
            }
        }

        return failures;
    }

    private sealed record PublicationCleanupFailure(
        string Phase,
        string Operation,
        string TransactionType,
        Exception Exception)
    {
        public string Diagnostic =>
            $"Hotfix publication transaction {TransactionType} {Operation} failed during {Phase} cleanup: {Exception.Message}";
    }

    private void LogReloadResult(HotfixReloadResult result)
    {
        if (_logger is null)
        {
            return;
        }

        if (result.Status == HotfixReloadStatus.SucceededWithWarnings)
        {
            _logger.LogWarning(
                "Hotfix reload succeeded with {WarningCount} warning(s) from {HotfixPath}. LakonaBuildTag={LakonaBuildTag}. Version={Version}. Diagnostics={Diagnostics}",
                result.Diagnostics.Count,
                result.Current.SourcePath,
                GetBuildTag(),
                result.Current.Version,
                string.Join(Environment.NewLine, result.Diagnostics));
            return;
        }

        if (result.Succeeded)
        {
            _logger.LogInformation(
                "Hotfix reload succeeded from {HotfixPath} with {MethodCount} method(s). LakonaBuildTag={LakonaBuildTag}. Version={Version}.",
                result.Current.SourcePath,
                result.Current.Methods.Count,
                GetBuildTag(),
                result.Current.Version);
            return;
        }

        _logger.LogError(
            "Hotfix reload failed for {HotfixPath}: {ErrorMessage}",
            result.RequestedPath ?? result.Current.SourcePath ?? "(unresolved)",
            result.ErrorMessage ?? string.Join(Environment.NewLine, result.Diagnostics));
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

    private async Task<IReadOnlyList<Exception>> ObserveAndLogRetirementAsync(
        HotfixRuntimeSnapshot runtime,
        string phase,
        string? version,
        string? sourcePath)
    {
        var failures = await runtime.RetirementCompletion.ConfigureAwait(false);
        LogResourceCleanupResult(failures, phase, version, sourcePath);
        return failures;
    }

    private void LogResourceCleanupResult(
        IReadOnlyList<Exception> failures,
        string phase,
        string? version,
        string? sourcePath)
    {
        if (_logger is null)
        {
            return;
        }

        if (failures.Count == 0)
        {
            _logger.LogInformation(
                "Hotfix generation unloaded during {Phase}. Version={HotfixVersion}. SourcePath={HotfixPath}.",
                phase,
                version ?? "(unknown)",
                sourcePath ?? "(unresolved)");
            return;
        }

        foreach (var failure in failures)
        {
            _logger.LogError(
                failure,
                "Hotfix resource cleanup failed during {Phase} for version {HotfixVersion}: {CleanupError}",
                phase,
                version,
                failure.Message);
        }
    }

}
