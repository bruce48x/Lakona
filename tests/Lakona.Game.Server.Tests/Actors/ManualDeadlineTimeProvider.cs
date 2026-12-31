using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

internal sealed class ManualDeadlineTimeProvider : TimeProvider
{
    private readonly TaskCompletionSource timerScheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ManualTimer? timer;
    private long timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref timestamp);

    public void AdvanceWithoutFiring(TimeSpan elapsed) => Interlocked.Add(ref timestamp, elapsed.Ticks);

    public Task TimerScheduled => timerScheduled.Task;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Expire()
    {
        Assert.NotNull(timer);
        timer.Fire();
    }

    private sealed class ManualTimer(
        ManualDeadlineTimeProvider clock,
        TimerCallback callback,
        object? state) : ITimer
    {
        private TimeSpan dueTime;

        public bool Change(TimeSpan newDueTime, TimeSpan period)
        {
            dueTime = newDueTime;
            if (dueTime != Timeout.InfiniteTimeSpan) clock.timerScheduled.TrySetResult();
            return true;
        }

        public void Fire()
        {
            if (dueTime == Timeout.InfiniteTimeSpan) return;
            clock.AdvanceWithoutFiring(dueTime);
            callback(state);
        }

        public void Dispose()
        {
            dueTime = Timeout.InfiniteTimeSpan;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return default;
        }
    }
}
