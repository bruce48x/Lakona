using Lakona.Game.Server.Hotfix.Timers;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Server.Hotfix.Dispatch;

internal sealed class HotfixDispatchRuntimeScope : IDisposable
{
    private static readonly AsyncLocal<HotfixDispatchRuntimeContext?> CurrentContext = new();
    private readonly HotfixDispatchRuntimeContext _context;

    private HotfixDispatchRuntimeScope(HotfixRuntimeSnapshotLease lease, ILakonaTimerBackend? timerBackend)
    {
        _context = new HotfixDispatchRuntimeContext(lease, timerBackend, Current);
        CurrentContext.Value = _context;
    }

    internal static HotfixDispatchRuntimeContext? Current => ResolveCurrent(out _);

    internal static HotfixRuntimeSnapshot? CurrentSnapshot
    {
        get
        {
            ResolveCurrent(out var snapshot);
            return snapshot;
        }
    }

    internal static IServiceProvider? CurrentServices => CurrentSnapshot?.Services;

    internal static HotfixDispatchTable? CurrentTable => CurrentSnapshot?.DispatchTable;

    private static HotfixDispatchRuntimeContext? ResolveCurrent(out HotfixRuntimeSnapshot? snapshot)
    {
        // AsyncLocal values are copied between execution contexts, but each frame's
        // lifetime is shared. Another Task may have released one or more top frames.
        for (var context = CurrentContext.Value; context is not null; context = context.Previous)
        {
            if (context.TryGetSnapshot(out var active))
            {
                snapshot = active;
                return context;
            }
        }
        snapshot = null;
        return null;
    }

    // Resolve the candidate's dependencies before any participant can reserve
    // resources. Entering the prepared scope later performs no service lookups.
    internal readonly struct Binding
    {
        private readonly HotfixRuntimeSnapshot snapshot;
        private readonly ILakonaTimerBackend? timerBackend;

        internal Binding(HotfixRuntimeSnapshot snapshot)
        {
            this.snapshot = snapshot;
            timerBackend = snapshot.DispatchTable is null
                ? null
                : snapshot.Services.GetService<ILakonaTimerBackend>();
        }

        internal HotfixRuntimeSnapshotLease AcquireLease() =>
            snapshot.TryAcquireLease(parent: null, this) ?? throw new ObjectDisposedException(nameof(HotfixRuntimeSnapshot));

        internal HotfixDispatchRuntimeScope? Enter(HotfixRuntimeSnapshotLease lease)
        {
            if (!ReferenceEquals(snapshot, lease.Snapshot))
                throw new InvalidOperationException("A prepared dispatch scope belongs to a different generation.");
            return snapshot.DispatchTable is null ? null : new HotfixDispatchRuntimeScope(lease, timerBackend);
        }
    }

    internal static HotfixDispatchRuntimeScope Enter(HotfixRuntimeSnapshotLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return new Binding(lease.Snapshot).Enter(lease)
            ?? throw new InvalidOperationException("A hotfix dispatch runtime scope requires a dispatch table.");
    }

    internal static IDisposable? EnterTimerScope()
    {
        var context = ResolveCurrent(out _);
        return context is not { TimerBackend: { } timerBackend }
            ? null
            : LakonaTimerExecutionScope.EnterCallback(timerBackend, context.Lease);
    }

    public void Dispose()
    {
        if (!_context.Deactivate() || !ReferenceEquals(CurrentContext.Value, _context))
        {
            return;
        }

        CurrentContext.Value = Current;
    }
}

internal sealed class HotfixDispatchRuntimeContext
{
    private int _isActive;

    public HotfixDispatchRuntimeContext(HotfixRuntimeSnapshotLease lease, ILakonaTimerBackend? timerBackend,
        HotfixDispatchRuntimeContext? previous)
    {
        Lease = lease ?? throw new ArgumentNullException(nameof(lease));
        TimerBackend = timerBackend;
        Previous = previous;
        _isActive = 1;
    }

    public HotfixRuntimeSnapshotLease Lease { get; }

    internal HotfixDispatchRuntimeContext? Previous { get; }

    public HotfixRuntimeSnapshot Snapshot => Lease.Snapshot;

    public ILakonaTimerBackend? TimerBackend { get; }

    public bool IsActive => Volatile.Read(ref _isActive) != 0;

    public bool TryGetSnapshot(out HotfixRuntimeSnapshot snapshot)
    {
        var current = Lease.ActiveSnapshot;
        if (current is not null && IsActive)
        {
            snapshot = current;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public bool TryGetServices(out IServiceProvider services)
    {
        if (TryGetSnapshot(out var snapshot))
        {
            services = snapshot.Services;
            return true;
        }

        services = null!;
        return false;
    }

    public bool Deactivate() => Interlocked.Exchange(ref _isActive, 0) != 0;
}
