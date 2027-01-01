using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task A_hosted_scheduler_failure_exits_the_server_runner_with_the_original_cause()
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new IOException("hosted timer failed");
        var clock = new ControlledDeadlineClock { ScheduleError = failure };
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock).AddLakonaTimers();
        var host = builder.Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var scheduler = host.Services.GetRequiredService<LakonaTimerScheduler>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await using var source = SchedulerFixture.Create(TimeProvider.System);
        source.Add("hosted", clock.GetUtcNow().AddHours(1));
        var run = LakonaGameServerRunner.RunAsync(host);
        try
        {
            await started.Task.WaitAsync(FailureDeadline, ct);
            scheduler.Add(Assert.Single(source.Scheduler.Descriptors), TimeSpan.FromHours(1));
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(FailureDeadline, ct)));
            Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.False(failure.Data.Contains("Lakona.HostDisposalFailure"));
        }
        finally
        {
            if (!run.IsCompleted)
            {
                lifetime.StopApplication();
                await Record.ExceptionAsync(() => run.WaitAsync(FailureDeadline, ct));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_callback_holds_its_registration_and_all_disposers_until_it_returns(bool failLoop)
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new IOException("next deadline failed");
        var time = new ControlledDeadlineClock();
        var lifetime = new RecordingLifetime();
        var fixture = SchedulerFixture.Create(time, lifetime: lifetime);
        Task stop;
        Task disposal;
        TimerCallbackLog.BlockValue = "held";
        try
        {
            await fixture.StartAsync(ct);
            var held = fixture.Add("held", time.GetUtcNow());
            await TimerCallbackLog.WaitForValueAsync("held", ct);
            if (failLoop)
            {
                time.ScheduleError = failure;
                fixture.Add("never", time.GetUtcNow().AddHours(1));
                await lifetime.Requested.Task.WaitAsync(FailureDeadline, ct);
            }

            using var impatient = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var cancelledWait = fixture.StopAsync(impatient.Token);
            await impatient.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
            stop = fixture.StopAsync(ct);
            disposal = fixture.Scheduler.DisposeAsync().AsTask();
            Assert.Same(disposal, fixture.Scheduler.DisposeAsync().AsTask());
            Assert.False(disposal.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.True(fixture.Contains(held));
        }
        finally { TimerCallbackLog.ReleaseBlocked(); }

        var expected = failLoop ? failure : null;
        Assert.Same(expected, await Record.ExceptionAsync(() => stop.WaitAsync(FailureDeadline, ct)));
        Assert.Same(expected, await Record.ExceptionAsync(() => disposal.WaitAsync(FailureDeadline, ct)));
        Assert.Same(expected, Record.Exception(fixture.Scheduler.Dispose));
        Assert.Same(expected, await Record.ExceptionAsync(() => fixture.DisposeAsync().AsTask()));
        Assert.Empty(fixture.Scheduler.Descriptors);
        Assert.Equal(new[] { "held" }, TimerCallbackLog.Values);
        Assert.Equal(failLoop ? 1 : 0, lifetime.Requests);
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
