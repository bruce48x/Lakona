using Lakona.Game.Server.Timing;

namespace Lakona.Game.Server.Actors;

/// <summary>
/// Monotonic time available to publish a turn. The default value has no deadline.
/// The queued work itself never owns this deadline or the caller's cancellation.
/// </summary>
internal readonly struct ActorAdmissionDeadline(TimeProvider clock, TimeSpan duration)
{
    private readonly MonotonicDeadline? budget = new MonotonicDeadline(clock, duration);

    public TimeSpan Remaining => budget?.Remaining ?? TimeSpan.MaxValue;

    public TimeSpan NextDelay => budget?.NextDelay ?? Timeout.InfiniteTimeSpan;

    public void ThrowIfExpired(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Remaining == TimeSpan.Zero)
            throw new OperationCanceledException("Actor deadline expired before mailbox acceptance.", cancellationToken);
    }
}
