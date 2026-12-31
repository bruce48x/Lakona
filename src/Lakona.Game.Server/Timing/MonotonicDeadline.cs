namespace Lakona.Game.Server.Timing;

/// <summary>A relative deadline measured from one monotonic timestamp, independent of wall clock changes.</summary>
internal readonly struct MonotonicDeadline(TimeProvider clock, TimeSpan duration)
{
    // A single runtime timer reserves uint.MaxValue for infinite waits.
    internal static readonly TimeSpan MaximumTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private readonly long _started = clock.GetTimestamp();

    public TimeSpan Remaining
    {
        get
        {
            var elapsed = clock.GetElapsedTime(_started);
            return elapsed >= duration ? TimeSpan.Zero : duration - elapsed;
        }
    }

    public TimeSpan NextDelay
    {
        get
        {
            var remaining = Remaining;
            if (remaining >= MaximumTimerDelay) return MaximumTimerDelay;
            // Round only the sleep. Keep the original precision when checking expiry.
            var milliseconds = (remaining.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            return TimeSpan.FromMilliseconds(milliseconds);
        }
    }
}
