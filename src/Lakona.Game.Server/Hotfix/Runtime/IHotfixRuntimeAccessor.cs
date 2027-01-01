using System.ComponentModel;
using System.Reflection;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;

namespace Lakona.Game.Server.Hotfix;

public interface IHotfixRuntimeAccessor
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    HotfixRuntimeSnapshot Current { get; }

    HotfixRuntimeSnapshotLease AcquireCurrent()
    {
        return Current.AcquireLease();
    }
}

public sealed class HotfixRuntimeSnapshot
{
    private object? _owner;

    internal bool BelongsTo(object owner) => ReferenceEquals(Volatile.Read(ref _owner), owner);

    internal void BindOwner(object owner)
    {
        if (Interlocked.CompareExchange(ref _owner, owner, null) is { } existing && !ReferenceEquals(owner, existing))
            throw new InvalidOperationException("A Hotfix runtime cannot be published by another manager.");
    }

    public HotfixRuntimeSnapshot(IHotfixServiceInvoker invoker, IServiceProvider services)
        : this(invoker, services, onRetired: null)
    {
    }

    public HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        IReadOnlyList<ActorPlacementDeclaration> actorPlacements)
        : this(
            invoker,
            services,
            dispatchTable: null,
            hotfixServices: services,
            mainAssembly: null,
            loadContext: null,
            sourceVersion: null,
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired: null,
            actorPlacements: actorPlacements)
    {
    }

    public HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        IReadOnlyList<HotfixHttpEndpointDescriptor> httpEndpoints)
        : this(
            invoker,
            services,
            dispatchTable: null,
            hotfixServices: services,
            mainAssembly: null,
            loadContext: null,
            sourceVersion: null,
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired: null,
            httpEndpoints: httpEndpoints)
    {
    }

    public HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        IReadOnlyList<ActorStartupDeclaration> actorStartups,
        string? sourceVersion)
        : this(
            invoker,
            services,
            dispatchTable: null,
            hotfixServices: services,
            mainAssembly: null,
            loadContext: null,
            sourceVersion: sourceVersion,
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired: null,
            actorStartups: actorStartups)
    {
    }

    public HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        IReadOnlyList<ActorStartupDeclaration> actorStartups,
        IReadOnlyList<ActorPlacementDeclaration> actorPlacements,
        string? sourceVersion = null)
        : this(
            invoker, services, null, services, null, null, sourceVersion, null,
            ownsRuntimeResources: false, onRetired: null,
            actorStartups: actorStartups, actorPlacements: actorPlacements)
    {
    }

    internal HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        Action? onRetired)
        : this(
            invoker,
            services,
            dispatchTable: null,
            hotfixServices: services,
            mainAssembly: null,
            loadContext: null,
            sourceVersion: null,
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired)
    {
    }

    internal HotfixRuntimeSnapshot(
        IHotfixServiceInvoker invoker,
        IServiceProvider services,
        HotfixDispatchTable? dispatchTable,
        IServiceProvider? hotfixServices,
        Assembly? mainAssembly,
        HotfixAssemblyLoadContext? loadContext,
        string? sourceVersion,
        string? sourcePath,
        bool ownsRuntimeResources,
        Action? onRetired,
        IReadOnlyList<ActorStartupDeclaration>? actorStartups = null,
        IReadOnlyList<ActorPlacementDeclaration>? actorPlacements = null,
        IReadOnlyList<HotfixHttpEndpointDescriptor>? httpEndpoints = null)
    {
        Invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        Services = services ?? throw new ArgumentNullException(nameof(services));
        DispatchTable = dispatchTable;
        HotfixServices = hotfixServices ?? services;
        MainAssembly = mainAssembly;
        LoadContext = loadContext;
        SourceVersion = sourceVersion;
        SourcePath = sourcePath;
        ActorStartups = actorStartups?.ToArray() ?? [];
        ActorPlacements = actorPlacements?.ToArray() ?? [];
        HttpEndpoints = httpEndpoints?.ToArray() ?? dispatchTable?.HttpEndpoints ?? [];
        ActorTypes = (dispatchTable?.ActorTypes ?? [])
            .Concat(ActorStartups.Select(static startup => startup.ActorType))
            .Concat(ActorPlacements.Select(static placement => placement.ActorType))
            .Distinct()
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .ToArray();
        ActorLifecycleDispatch = new ActorLifecycleDispatchCatalog(ActorTypes);
        _ownsRuntimeResources = ownsRuntimeResources;
        _onRetired = onRetired;
    }

    private readonly Action? _onRetired;
    private readonly bool _ownsRuntimeResources;
    private readonly TaskCompletionSource<IReadOnlyList<Exception>> _retirementCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _referenceCount;
    private int _retired;
    private int _retirementCompleted;
    private Func<ValueTask>? _beforeCleanup;

    public IHotfixServiceInvoker Invoker { get; }

    public IServiceProvider Services { get; }

    public HotfixDispatchTable? DispatchTable { get; }

    public IServiceProvider HotfixServices { get; }

    public Assembly? MainAssembly { get; }

    internal HotfixAssemblyLoadContext? LoadContext { get; }

    public string? SourceVersion { get; }

    public string? SourcePath { get; }

    public IReadOnlyList<ActorStartupDeclaration> ActorStartups { get; }

    public IReadOnlyList<ActorPlacementDeclaration> ActorPlacements { get; }

    public IReadOnlyList<HotfixHttpEndpointDescriptor> HttpEndpoints { get; }

    internal IReadOnlyList<Type> ActorTypes { get; }

    internal ActorLifecycleDispatchCatalog ActorLifecycleDispatch { get; }

    public HotfixRuntimeSnapshotLease AcquireLease() =>
        TryAcquireLease(parent: null) ?? throw new ObjectDisposedException(nameof(HotfixRuntimeSnapshot));

    internal HotfixRuntimeSnapshotLease? TryAcquireLease(HotfixDispatchRuntimeContext? parent,
        HotfixDispatchRuntimeScope.Binding? binding = null)
    {
        while (true)
        {
            var observed = Volatile.Read(ref _referenceCount);
            if (parent is null ? Volatile.Read(ref _retired) != 0 : observed == 0)
            {
                return null;
            }
            if (Interlocked.CompareExchange(ref _referenceCount, observed + 1, observed) == observed)
            {
                break;
            }
        }

        // Reserve a reference before checking admission. A child may follow its
        // live parent through retirement, even if the parent exits immediately after this check.
        var admitted = parent is null
            ? Volatile.Read(ref _retired) == 0
            : parent.TryGetSnapshot(out var pinned) && ReferenceEquals(pinned, this);
        if (!admitted)
        {
            ReleaseLease();
            return null;
        }

        try
        {
            return new HotfixRuntimeSnapshotLease(this, binding);
        }
        catch
        {
            ReleaseLease();
            throw;
        }
    }

    internal void Retire(Func<ValueTask>? beforeCleanup = null)
    {
        // Final shutdown attaches its hook before closing generation admission. The same
        // existing lease count protects both component Stop and provider cleanup.
        if (beforeCleanup is not null)
        {
            if (Volatile.Read(ref _retired) != 0) throw new InvalidOperationException("Generation is already retired.");
            _beforeCleanup = beforeCleanup;
        }
        if (Interlocked.Exchange(ref _retired, 1) == 0 && Volatile.Read(ref _referenceCount) == 0)
        {
            CompleteRetirement();
        }
    }

    internal async ValueTask RetireAsync()
    {
        Retire();
        var failures = await RetirementCompletion.ConfigureAwait(false);
        if (failures.Count != 0) throw new AggregateException("Hotfix runtime retirement cleanup failed.", failures);
    }

    internal Task<IReadOnlyList<Exception>> RetirementCompletion => _retirementCompletion.Task;

    internal void ReleaseLease()
    {
        var remaining = Interlocked.Decrement(ref _referenceCount);
        if (remaining < 0)
        {
            throw new InvalidOperationException("Hotfix runtime snapshot lease reference count became negative.");
        }

        if (remaining == 0 && Volatile.Read(ref _retired) != 0)
        {
            CompleteRetirement();
        }
    }

    private void CompleteRetirement()
    {
        if (Interlocked.Exchange(ref _retirementCompleted, 1) != 0)
        {
            return;
        }

        _ = CompleteRetirementAsync();
    }

    private async Task CompleteRetirementAsync()
    {
        var failures = new List<Exception>();
        try
        {
            if (_beforeCleanup is { } beforeCleanup)
            {
                try { await beforeCleanup().ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
                finally { _beforeCleanup = null; }
            }
            if (_ownsRuntimeResources)
                failures.AddRange(await HotfixResourceCleanup.RunAsync(DispatchTable, HotfixServices, LoadContext).ConfigureAwait(false));
            _onRetired?.Invoke();
        }
        catch (Exception exception)
        {
            failures.Add(HotfixResourceCleanup.Failure("retirement callback", exception));
        }
        finally
        {
            _retirementCompletion.TrySetResult(failures.AsReadOnly());
        }
    }
}
