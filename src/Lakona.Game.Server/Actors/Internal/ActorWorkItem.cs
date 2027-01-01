using System.Diagnostics;

namespace Lakona.Game.Server.Actors.Internal;

internal sealed record ActorWorkItem(
    Func<IActor, object, CancellationToken, ValueTask<object?>> Callback,
    object State,
    CancellationToken CancellationToken,
    ActorWorkAdmission? Admission = null)
{
    internal Lakona.Rpc.Server.RpcResponsePublicationScope? Publications { get; } =
        Lakona.Rpc.Server.RpcResponsePublicationScope.Capture();
    internal string MessageType => State.GetType().FullName ?? State.GetType().Name;
}

internal sealed record ActorMailboxEntry(
    ActorWorkItem Work,
    TaskCompletionSource<object?>? Response,
    IReadOnlyList<ActorId> CallChain,
    ActivityContext ParentActivityContext,
    ActorCallContext? Caller = null);

internal sealed class ActorCallContext
{
    private int _active = 1;

    private readonly ActorCallContext? caller;
    private readonly Task? response;

    internal ActorCallContext(ActorId actorId, IReadOnlyList<ActorId> callChain,
        ActorCallContext? caller = null, Task? response = null)
    {
        ActorId = actorId;
        CallChain = callChain;
        this.caller = caller;
        this.response = response;
    }

    internal ActorId ActorId { get; }

    internal IReadOnlyList<ActorId> CallChain { get; }

    // Diagnostics retain causal ancestry. A live dependency additionally requires
    // that the caller is still in that turn and waiting for this specific reply.
    internal ActorCallContext? WaitingCaller =>
        caller is { IsActive: true } && response is { IsCompleted: false } ? caller : null;

    internal bool IsActive => Volatile.Read(ref _active) != 0;

    internal void Deactivate()
    {
        Volatile.Write(ref _active, 0);
    }
}

internal enum ActorMailboxStopResult
{
    Stopped,
    TimedOut
}
