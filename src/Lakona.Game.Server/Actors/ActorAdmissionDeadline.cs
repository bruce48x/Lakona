namespace Lakona.Game.Server.Actors;

/// <summary>
/// Monotonic time available to publish a turn. The default value has no deadline.
/// The queued work itself never owns this deadline or the caller's cancellation.
/// </summary>
internal readonly struct ActorAdmissionDeadline(TimeProvider clock, TimeSpan duration)
{
    private readonly long startedAt = clock.GetTimestamp();

    public TimeSpan Remaining
    {
        get
        {
            if (clock is null) return TimeSpan.MaxValue;
            var remaining = duration - clock.GetElapsedTime(startedAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void ThrowIfExpired(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Remaining == TimeSpan.Zero)
            throw new OperationCanceledException("Actor deadline expired before mailbox acceptance.", cancellationToken);
    }
}
