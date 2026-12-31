using Lakona.Game.Cluster;

namespace Lakona.Game.Server.Actors;

public interface IActorDirectory
{
    ValueTask<ActorDirectoryRecord?> ResolveAsync(
        ActorId actorId,
        CancellationToken cancellationToken = default);

    ValueTask<ActorActivationAcquireResult> AcquireAsync(
        ActorId actorId,
        NodeReference proposedOwner,
        ActorActivationId proposedActivation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases an activation of the confirmed local process in the built-in directory.
    /// Use <see cref="ReleaseClaimAsync"/> when cleaning up on behalf of another process.
    /// </summary>
    ValueTask<bool> ReleaseAsync(
        ActorId actorId,
        ActorActivationId expectedActivation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically removes only this host incarnation's exact activation.
    /// Absence succeeds. A different live claim returns false.
    /// Implementations must compare both fields at the point of removal.
    /// </summary>
    ValueTask<bool> ReleaseClaimAsync(
        ActorId actorId,
        NodeReference expectedOwner,
        ActorActivationId expectedActivation,
        CancellationToken cancellationToken = default) =>
        throw new ActorDirectoryUnavailableException(
            "The Actor Directory must implement atomic owner and activation release.");
}
