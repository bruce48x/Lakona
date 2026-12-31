using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed class ClusterInvocationLifetimeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Timer_cannot_leak_callback_failures_or_release_a_running_registration(
        bool callbackFails, bool loggerFails)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock();
        var logger = new ThrowingLogger<ClusterInvocationLifetime>(LogLevel.Error);
        var lifetime = ClusterInvocationLifetime.FromTimeToLive(
            TimeSpan.FromSeconds(5), clock, ct, loggerFails ? logger : null);
        var timer = await clock.NextAsync(ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new IOException("callback failed");
        var calls = 0;
        using var normal = lifetime.Token.Register(() => Interlocked.Increment(ref calls));
        using var registration = lifetime.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            if (callbackFails) throw error;
        });
        clock.Advance(timer.Delay);
        Task disposal;
        try
        {
            await Task.Run(timer.Fire, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(lifetime.Token.IsCancellationRequested);
            Assert.True(lifetime.IsExpired);
            timer.Fire();
            disposal = lifetime.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await disposal.WaitAsync(TimeSpan.FromSeconds(5), ct);
        timer.Fire();
        Assert.Equal(1, calls);
        Assert.Equal(loggerFails ? 1 : 0, logger.Attempts);
        if (callbackFails)
        {
            var errors = Assert.IsType<AggregateException>(lifetime.CleanupFailure).Flatten().InnerExceptions;
            Assert.Contains(error, errors);
            if (loggerFails) Assert.Contains(errors, failure => failure.Message == "Injected logger failure.");
        }
        else Assert.Null(lifetime.CleanupFailure);
    }

    [Fact]
    public async Task Remaining_time_uses_monotonic_time_after_deadline_conversion()
    {
        var time = new ManualMonotonicTimeProvider(
            new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero));
        await using var lifetime = ClusterInvocationLifetime.FromDeadline(
            time.GetUtcNow().AddSeconds(10),
            time,
            TestContext.Current.CancellationToken);

        time.JumpUtc(TimeSpan.FromDays(7));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(2));

        Assert.Equal(TimeSpan.FromSeconds(8), lifetime.Remaining);
        Assert.False(lifetime.Token.IsCancellationRequested);
    }

    private sealed class ManualMonotonicTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset currentUtcNow = utcNow;
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => currentUtcNow;

        public override long GetTimestamp() => timestamp;

        public void JumpUtc(TimeSpan amount) => currentUtcNow += amount;

        public void AdvanceMonotonic(TimeSpan amount) => timestamp += amount.Ticks;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) => new NoopTimer();

        private sealed class NoopTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => default;
        }
    }
}
