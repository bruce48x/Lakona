using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class LakonaTimerSchedulerTests
{
    private static readonly TimeSpan FailureDeadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_terminal_worker_failure_fences_registration_and_stops_the_host_once(bool dispatch)
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new IOException(dispatch ? "dispatch failed" : "arming failed");
        var lifetime = new RecordingLifetime();
        var logger = new ThrowingLogger<LakonaTimerScheduler>(LogLevel.Error);
        TimeProvider time = dispatch
            ? new DispatchFaultClock(failure)
            : new ControlledDeadlineClock { ScheduleError = failure };
        var fixture = SchedulerFixture.Create(time, lifetime: lifetime, logger: logger);
        try
        {
            var now = time.GetUtcNow();
            fixture.Add("failed", dispatch ? now : now.AddDays(1));
            if (time is DispatchFaultClock clock) clock.Arm();
            await fixture.StartAsync(ct);
            await lifetime.Requested.Task.WaitAsync(FailureDeadline, ct);
            var rejected = Assert.Throws<InvalidOperationException>(() => fixture.Add("late", now));
            Assert.Same(failure, rejected.InnerException);
            var restart = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.StartAsync(ct));
            Assert.Same(failure, restart.InnerException);
            Assert.Equal(1, fixture.SchedulerLoopCount);
            Assert.Equal(1, lifetime.Requests);
            Assert.Equal(1, logger.Attempts);
            Assert.Empty(TimerCallbackLog.Values);
            var stopped = await Assert.ThrowsAsync<IOException>(() => fixture.StopAsync(ct).WaitAsync(FailureDeadline, ct));
            Assert.Same(failure, stopped);
        }
        finally
        {
            var disposed = await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask().WaitAsync(FailureDeadline, ct));
            Assert.Same(failure, disposed);
        }
    }

    [Fact]
    public async Task Callback_and_logging_failures_do_not_end_the_scheduler()
    {
        var ct = TestContext.Current.CancellationToken;
        var lifetime = new RecordingLifetime();
        var logger = new ThrowingLogger<LakonaTimerScheduler>(LogLevel.Warning);
        await using var fixture = SchedulerFixture.Create(TimeProvider.System, lifetime: lifetime, logger: logger);
        await fixture.StartAsync(ct);
        fixture.Add("fail", DateTimeOffset.UtcNow);
        await TimerCallbackLog.WaitForValueAsync("fail", ct);
        fixture.Add("next", DateTimeOffset.UtcNow);
        await TimerCallbackLog.WaitForValueAsync("next", ct);
        await fixture.StopAsync(ct);
        Assert.Single(fixture.Observer.Failed);
        Assert.Equal(1, logger.Attempts);
        Assert.Equal(0, lifetime.Requests);
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests;
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication()
        {
            Interlocked.Increment(ref Requests);
            Requested.TrySetResult();
        }
    }

    // One due timer leaves the heap empty. After its UTC observation the next
    // monotonic read belongs to the dispatch worker claiming that timer.
    private sealed class DispatchFaultClock(Exception failure) : TimeProvider
    {
        private volatile bool armed;
        private volatile bool observed;
        public void Arm() => armed = true;
        public override DateTimeOffset GetUtcNow()
        {
            if (armed) observed = true;
            return DateTimeOffset.UnixEpoch;
        }
        public override long GetTimestamp() => observed ? throw failure : 0;
    }
}
