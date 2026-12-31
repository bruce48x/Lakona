namespace Lakona.Game.Server.Actors;

// Acceptance transfers admission to the actual turn. Complete it on execution
// or terminal mailbox failure, independently of the caller's wait.
internal interface IActorActivationDispatcher
{
    ActorTellResult TryTellExact(
        Type actorType,
        ActorId actorId,
        ActorActivationId activationId,
        Func<IActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken = default,
        ActorWorkAdmission? admission = null,
        ActorAdmissionDeadline deadline = default);

    ValueTask<object?> AskExactAsync(
        Type actorType,
        ActorId actorId,
        ActorActivationId activationId,
        Func<IActor, CancellationToken, ValueTask<object?>> message,
        CancellationToken cancellationToken = default,
        ActorWorkAdmission? admission = null,
        ActorAdmissionDeadline deadline = default);
}
