using System.Threading.Channels;

namespace Lakona.Game.Server.Tests;

/// <summary>Records actual timer requests. Advancing the clock and firing a timer are independent.</summary>
internal sealed class ControlledDeadlineClock : TimeProvider
{
    private readonly Channel<Scheduled> _scheduled = Channel.CreateUnbounded<Scheduled>();
    private long _timestamp;

    private int _disposedTimers;
    public int DisposedTimers => Volatile.Read(ref _disposedTimers);
    public bool RejectChange { get; set; }
    public Exception? ScheduleError { get; set; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
    public void Advance(TimeSpan duration) => Interlocked.Add(ref _timestamp, duration.Ticks);

    public Task<Scheduled> NextAsync(CancellationToken token) =>
        _scheduled.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (ScheduleError is { } error) throw error;
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    internal sealed record Scheduled(TimeSpan Delay, Action Fire);

    private sealed class ManualTimer(ControlledDeadlineClock clock, TimerCallback callback, object? state) : ITimer
    {
        private int _disposed;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException("Expected a one-shot timer.");
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                if (clock.RejectChange) return false;
                if (clock.ScheduleError is { } error) throw error;
                clock._scheduled.Writer.TryWrite(new Scheduled(dueTime, () => callback(state)));
            }
            return true;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Increment(ref clock._disposedTimers);
        }
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }
}
