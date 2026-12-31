using Lakona.Game.Server.Actors;

namespace Lakona.Game.Server.Hotfix.Timers;

internal sealed class LakonaTimerExecutionScope : IDisposable
{
    private static readonly AsyncLocal<LakonaTimerExecutionContext?> CurrentContext = new();

    private readonly LakonaTimerExecutionContext? caller;

    private LakonaTimerExecutionScope(
        ILakonaTimerBackend backend,
        HotfixRuntimeSnapshotLease? runtimeContext,
        bool callback = false)
    {
        caller = Current;
        // The invoking flow may restore its caller. Tasks captured by a callback
        // must never walk out of that callback and inherit the caller's authority.
        Context = new LakonaTimerExecutionContext(backend, runtimeContext, callback ? null : caller, callback);
        CurrentContext.Value = Context;
    }

    internal LakonaTimerExecutionContext Context { get; }

    internal static LakonaTimerExecutionContext? Current => Resolve(CurrentContext.Value);

    private static LakonaTimerExecutionContext? Resolve(LakonaTimerExecutionContext? frame)
    {
        var turn = ActorActivationCatalog.ActiveTurnIdentity;
        if (frame?.Callback is { IsActive: false }) return null;
        for (; frame is not null; frame = frame.Previous)
        {
            if (!ReferenceEquals(frame.Turn, turn)) return null;
            if (frame.IsActive) return frame;
        }
        return null;
    }

    internal static LakonaTimerExecutionContext GetActiveContext()
    {
        var context = Current;
        if (context is null)
            throw new InvalidOperationException("Lakona timers can only be used inside an active hotfix execution scope.");
        return context;
    }

    internal static LakonaTimerExecutionScope Enter(
        ILakonaTimerBackend backend,
        HotfixRuntimeSnapshotLease? runtimeContext)
    {
        ArgumentNullException.ThrowIfNull(backend);

        return new LakonaTimerExecutionScope(backend, runtimeContext);
    }

    internal static LakonaTimerExecutionScope EnterCallback(
        ILakonaTimerBackend backend, HotfixRuntimeSnapshotLease lease) =>
        new(backend, lease, callback: true);

    public void Dispose()
    {
        var isCurrent = ReferenceEquals(CurrentContext.Value, Context) || ReferenceEquals(Current, Context);
        if (Context.Deactivate() && isCurrent)
            CurrentContext.Value = Resolve(caller);
    }
}

internal sealed class LakonaTimerExecutionContext(
    ILakonaTimerBackend backend,
    HotfixRuntimeSnapshotLease? runtimeContext,
    LakonaTimerExecutionContext? previous,
    bool callback)
{
    private int active = 1;

    internal ILakonaTimerBackend Backend { get; } = backend;
    internal HotfixRuntimeSnapshotLease? RuntimeContext { get; } = runtimeContext;
    internal LakonaTimerExecutionContext? Previous { get; } = previous;
    private readonly LakonaTimerExecutionContext? inheritedCallback = previous?.Callback;
    internal LakonaTimerExecutionContext? Callback => callback ? this : inheritedCallback;
    internal object? Turn { get; } = ActorActivationCatalog.ActiveTurnIdentity;

    internal bool IsActive => Volatile.Read(ref active) != 0
        && (RuntimeContext is null || RuntimeContext.ActiveSnapshot is not null);

    internal bool Deactivate() => Interlocked.Exchange(ref active, 0) != 0;
}
