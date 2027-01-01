using Lakona.Game.Server.TestingSupport;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Hotfix.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Tests;

[CollectionDefinition(TimerTestCollectionNames.TimerRuntime, DisableParallelization = true)]
public sealed class TimerSchedulerCollection;

internal static class TimerTestCollectionNames
{
    public const string TimerRuntime = "Lakona timer runtime tests";
}

[Collection(TimerTestCollectionNames.TimerRuntime)]
public sealed partial class LakonaTimerSchedulerTests : IDisposable
{
    public LakonaTimerSchedulerTests()
    {
        TimerCallbackLog.Reset();
    }

    public void Dispose()
    {
        TimerCallbackLog.Reset();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Burst_registration_coalesces_redundant_waits(bool concurrent)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(ct);
        time.BlockNextTimerCreation();
        fixture.Add("first", time.GetUtcNow().AddHours(1));
        try
        {
            await time.WaitForTimerCreationAsync(ct);
            if (concurrent)
                Parallel.For(0, 10_000, index => fixture.Add($"later-{index}", time.GetUtcNow().AddHours(2)));
            else
                for (var index = 0; index < 10_000; index++)
                    fixture.Add($"later-{index}", time.GetUtcNow().AddHours(2));
            time.ReleaseTimerCreation();
            await time.WaitForTimerCreatedAsync(2, ct);
            // Observe a quiet arming interval after the controlled producer burst.
            // This is a cost assertion, not a deadline/order assertion for callbacks.
            await time.WaitForArmingToSettleAsync(ct);
            Assert.Equal(2, time.TimerCreationCount);
            Assert.Equal(1, time.ActiveTimerCount);
            Assert.Empty(TimerCallbackLog.Values);
            time.Advance(TimeSpan.FromHours(2));
            await TimerCallbackLog.WaitForCountAsync(10_001, ct);
            await fixture.StopAsync(ct);
            Assert.Equal(10_001, TimerCallbackLog.Values.Distinct().Count());
            Assert.Equal(0, time.ActiveTimerCount);
        }
        finally { time.ReleaseTimerCreation(); }
    }

    [Fact]
    public async Task Earlier_timer_inserted_during_burst_arming_is_not_lost()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(ct);
        time.BlockNextTimerCreation();
        var later = fixture.Add("later", time.GetUtcNow().AddHours(1));
        try
        {
            await time.WaitForTimerCreationAsync(ct);
            Parallel.For(0, 1_000, index => fixture.Add($"burst-{index}", time.GetUtcNow().AddHours(2)));
            fixture.Add("early", time.GetUtcNow().AddSeconds(1));
            time.ReleaseTimerCreation();
            await time.WaitForDeadlineAsync(time.GetUtcNow().AddSeconds(1), ct);
            time.Advance(TimeSpan.FromSeconds(1));
            await TimerCallbackLog.WaitForValueAsync("early", ct);
            Assert.Equal(["early"], TimerCallbackLog.Values);
            Assert.True(fixture.Contains(later));
        }
        finally { time.ReleaseTimerCreation(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wake_and_expiry_cleanup_preserve_notifications_arriving_during_cancellation(bool expire)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(ct);
        var original = fixture.Add("original", time.GetUtcNow().AddSeconds(1));
        await time.WaitForDeadlineAsync(time.GetUtcNow().AddSeconds(1), ct);
        time.BlockNextTimerDisposal();
        try
        {
            if (expire) time.Advance(TimeSpan.FromSeconds(1));
            else fixture.Destroy(original);
            await time.WaitForTimerDisposalAsync(ct);
            // The previous wait is being torn down while this notification arrives.
            fixture.Add("new", time.GetUtcNow().AddMilliseconds(1));
            time.ReleaseTimerDisposal();
            await time.WaitForDeadlineAsync(time.GetUtcNow().AddMilliseconds(1), ct);
            time.Advance(TimeSpan.FromMilliseconds(1));
            await TimerCallbackLog.WaitForValueAsync("new", ct);
            await fixture.StopAsync(ct);
            Assert.Equal(expire ? new[] { "original", "new" } : new[] { "new" }, TimerCallbackLog.Values);
            Assert.Equal(0, time.ActiveTimerCount);
            Assert.Empty(fixture.Observer.Failed);
        }
        finally { time.ReleaseTimerDisposal(); }
    }

    [Fact]
    public async Task Periodic_rearm_survives_a_coalesced_burst_while_callback_is_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(ct);
        TimerCallbackLog.BlockValue = "periodic";
        var periodic = fixture.Add("periodic", time.GetUtcNow(), TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("periodic", ct);
        time.BlockNextTimerCreation();
        fixture.Add("later", time.GetUtcNow().AddHours(1));
        try
        {
            await time.WaitForTimerCreationAsync(ct);
            for (var index = 0; index < 1_000; index++)
                fixture.Add($"burst-{index}", time.GetUtcNow().AddHours(2));
            TimerCallbackLog.ReleaseBlocked();
            time.ReleaseTimerCreation();
            await time.WaitForDeadlineAsync(time.GetUtcNow().AddSeconds(1), ct);
            time.Advance(TimeSpan.FromSeconds(1));
            await TimerCallbackLog.WaitForCountAsync(2, ct);
            fixture.Destroy(periodic);
            await fixture.StopAsync(ct);
            Assert.Equal(["periodic", "periodic"], TimerCallbackLog.Values);
            Assert.Equal(0, time.ActiveTimerCount);
        }
        finally
        {
            time.ReleaseTimerCreation();
            TimerCallbackLog.ReleaseBlocked();
        }
    }

    [Fact]
    public async Task Shutdown_with_pending_burst_drains_running_callback_and_releases_waits()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(ct);
        TimerCallbackLog.BlockValue = "shutdown-burst";
        var running = fixture.Add("shutdown-burst", time.GetUtcNow());
        await TimerCallbackLog.WaitForValueAsync("shutdown-burst", ct);
        time.BlockNextTimerCreation();
        var later = fixture.Add("later", time.GetUtcNow().AddHours(1));
        try
        {
            await time.WaitForTimerCreationAsync(ct);
            for (var index = 0; index < 1_000; index++)
                fixture.Add($"burst-{index}", time.GetUtcNow().AddHours(2));
            var stop = fixture.StopAsync(ct);
            Assert.False(stop.IsCompleted);
            time.ReleaseTimerCreation();
            Assert.False(stop.IsCompleted);
            TimerCallbackLog.ReleaseBlocked();
            await stop.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(fixture.Contains(running));
            Assert.False(fixture.Contains(later));
            Assert.Equal(0, time.ActiveTimerCount);
            time.Advance(TimeSpan.FromHours(3));
            Assert.Equal(["shutdown-burst"], TimerCallbackLog.Values);
            await fixture.StopAsync(ct);
        }
        finally
        {
            time.ReleaseTimerCreation();
            TimerCallbackLog.ReleaseBlocked();
        }
    }

    [Fact]
    public async Task Repeated_delay_expiry_and_callback_completion_preserve_wakeups()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-15T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        fixture.Add("repeated", time.GetUtcNow().AddMilliseconds(1), TimeSpan.FromMilliseconds(1));
        await fixture.StartAsync(ct);
        for (var count = 1; count <= 1_000; count++)
        {
            await time.WaitForDeadlineAsync(time.GetUtcNow().AddMilliseconds(1), ct);
            time.Advance(TimeSpan.FromMilliseconds(1));
            await TimerCallbackLog.WaitForCountAsync(count, ct);
        }
        Assert.Empty(fixture.Observer.Failed);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(365)]
    public async Task Long_due_time_preserves_scheduler_and_new_earlier_timer(int days)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        fixture.Add("long", time.GetUtcNow().AddDays(days));
        await fixture.StartAsync(ct);
        await time.WaitForTimerCreatedAsync(ct);
        fixture.Add("early", time.GetUtcNow());
        await TimerCallbackLog.WaitForValueAsync("early", ct);
        Assert.Equal(["early"], TimerCallbackLog.Values);
        time.Advance(TimeSpan.FromDays(days - 1));
        fixture.Add("boundary", time.GetUtcNow());
        await TimerCallbackLog.WaitForValueAsync("boundary", ct);
        Assert.Equal(["early", "boundary"], TimerCallbackLog.Values);
        time.Advance(TimeSpan.FromDays(1));
        await TimerCallbackLog.WaitForValueAsync("long", ct);
        Assert.Equal(["early", "boundary", "long"], TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Maximum_period_keeps_registration_alive_without_overflowing_reschedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        var timer = fixture.Add("maximum-period", time.GetUtcNow(), TimeSpan.MaxValue);
        await fixture.StartAsync(ct);
        await TimerCallbackLog.WaitForValueAsync("maximum-period", ct);
        await time.WaitForTimerCreatedAsync(ct);
        fixture.Add("other", time.GetUtcNow());
        await TimerCallbackLog.WaitForValueAsync("other", ct);
        Assert.True(fixture.Contains(timer));
        Assert.Equal(["maximum-period", "other"], TimerCallbackLog.Values);
        Assert.Empty(fixture.Observer.Failed);
    }

    [Fact]
    public async Task Due_timers_dispatch_in_due_order()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(
            time,
            options: new LakonaTimerOptions { DispatchQueueCapacity = 16 });
        await fixture.StartAsync(cancellationToken);

        fixture.Add("third", time.GetUtcNow().AddSeconds(3));
        fixture.Add("first", time.GetUtcNow().AddSeconds(1));
        fixture.Add("second", time.GetUtcNow().AddSeconds(2));

        time.Advance(TimeSpan.FromSeconds(3));
        await TimerCallbackLog.WaitForCountAsync(3, cancellationToken);

        Assert.Equal(["first", "second", "third"], TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Backward_wall_clock_jump_does_not_stall_due_timer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        fixture.Add("monotonic-backward", time.GetUtcNow().AddSeconds(10));

        time.JumpUtc(TimeSpan.FromHours(-1));
        time.AdvanceMonotonic(TimeSpan.FromSeconds(10));

        await TimerCallbackLog.WaitForValueAsync("monotonic-backward", cancellationToken);
    }

    [Fact]
    public async Task Advance_while_scheduler_arms_delay_does_not_stall_due_timer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        var observer = new RecordingTimerSchedulerObserver { BlockQueued = true };
        await using var fixture = SchedulerFixture.Create(time, observer: observer);
        await fixture.StartAsync(cancellationToken);
        time.BlockNextTimerCreation();
        fixture.Add("arm-race", time.GetUtcNow().AddSeconds(1));

        try
        {
            await time.WaitForTimerCreationAsync(cancellationToken);
            time.Advance(TimeSpan.FromSeconds(100));
            time.ReleaseTimerCreation();
            await observer.WaitForQueuedAsync(cancellationToken);
            await TimerCallbackLog.WaitForValueAsync("arm-race", cancellationToken);
        }
        finally
        {
            time.ReleaseTimerCreation();
            observer.ReleaseQueued();
        }
    }

    [Fact]
    public async Task Repeated_partial_advances_while_scheduler_arms_delay_preserve_original_due_time()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        var observer = new RecordingTimerSchedulerObserver { BlockQueued = true };
        await using var fixture = SchedulerFixture.Create(time, observer: observer);
        await fixture.StartAsync(cancellationToken);
        time.BlockNextTimerCreations(2);
        fixture.Add("partial-arm-race", time.GetUtcNow().AddSeconds(1));

        try
        {
            await time.WaitForTimerCreationAsync(1, cancellationToken);
            time.Advance(TimeSpan.FromMilliseconds(250));
            time.ReleaseTimerCreation(1);
            await time.WaitForTimerCreatedAsync(1, cancellationToken);

            await time.WaitForTimerCreationAsync(2, cancellationToken);
            time.Advance(TimeSpan.FromMilliseconds(250));
            time.ReleaseTimerCreation(2);
            await time.WaitForTimerCreatedAsync(2, cancellationToken);
            await time.WaitForTimerCreatedAsync(3, cancellationToken);

            time.Advance(TimeSpan.FromMilliseconds(500));

            await observer.WaitForQueuedAsync(cancellationToken);
            await TimerCallbackLog.WaitForValueAsync("partial-arm-race", cancellationToken);
        }
        finally
        {
            time.ReleaseTimerCreation(1);
            time.ReleaseTimerCreation(2);
            observer.ReleaseQueued();
        }
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0.5, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void Arming_drift_correction_uses_one_millisecond_tolerance(
        double driftMilliseconds,
        bool expectedCorrection)
    {
        var requestedDelay = TimeSpan.FromSeconds(1);
        var remainingDelay = requestedDelay - TimeSpan.FromMilliseconds(driftMilliseconds);

        Assert.Equal(
            expectedCorrection,
            LakonaTimerScheduler.ShouldCorrectArmingDrift(requestedDelay, remainingDelay));
    }

    [Fact]
    public async Task Forward_wall_clock_jump_does_not_dispatch_before_monotonic_due_time()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        fixture.Add("monotonic-forward", time.GetUtcNow().AddSeconds(10));

        time.JumpUtc(TimeSpan.FromHours(1));
        fixture.Add("wake", time.GetUtcNow().AddHours(1));
        await Task.Delay(50, cancellationToken);

        Assert.DoesNotContain("monotonic-forward", TimerCallbackLog.Values);

        time.AdvanceMonotonic(TimeSpan.FromSeconds(10));
        await TimerCallbackLog.WaitForValueAsync("monotonic-forward", cancellationToken);
    }

    [Fact]
    public async Task Stale_heap_entries_are_skipped()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        var timerId = fixture.Add("stale", time.GetUtcNow().AddSeconds(1));

        fixture.Destroy(timerId);
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30, cancellationToken);

        Assert.Empty(TimerCallbackLog.Values);
        Assert.Equal(1, fixture.Observer.StaleHeapEntries);
    }

    [Fact]
    public async Task Destroy_is_idempotent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        var timerId = fixture.Add("destroy", time.GetUtcNow().AddSeconds(1));

        fixture.Destroy(timerId);
        fixture.Destroy(timerId);
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30, cancellationToken);

        Assert.Empty(TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Destroy_before_lease_prevents_dispatch()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        var timerId = fixture.Add("destroy-before-lease", time.GetUtcNow().AddSeconds(1));

        fixture.Destroy(timerId);
        await fixture.StartAsync(cancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30, cancellationToken);

        Assert.Empty(TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Destroy_after_worker_starts_before_lease_prevents_callback_entry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(
            time,
            runtimeAccessorFactory: snapshot => new BlockingRuntimeAccessor(snapshot));
        await fixture.StartAsync(cancellationToken);
        var timerId = fixture.Add("destroy-before-lease", time.GetUtcNow().AddSeconds(1));
        var runtimeAccessor = (BlockingRuntimeAccessor)fixture.RuntimeAccessor;

        time.Advance(TimeSpan.FromSeconds(1));
        try
        {
            await runtimeAccessor.WaitForAcquireStartedAsync(cancellationToken);
            fixture.Destroy(timerId);
            runtimeAccessor.ReleaseAcquire();
            await Task.Delay(50, cancellationToken);
        }
        finally
        {
            runtimeAccessor.ReleaseAcquire();
        }

        Assert.Empty(TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Destroy_while_queued_prevents_callback_entry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(
            time,
            options: new LakonaTimerOptions { DispatchQueueCapacity = 8 });
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "running";

        fixture.Add("running", time.GetUtcNow().AddSeconds(1));
        var queued = fixture.Add("queued", time.GetUtcNow().AddSeconds(1));
        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("running", cancellationToken);

        fixture.Destroy(queued);
        TimerCallbackLog.ReleaseBlocked();
        await Task.Delay(50, cancellationToken);

        Assert.DoesNotContain("queued", TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Destroy_while_running_preserves_callback_and_removes_periodic_follow_up()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "running";
        var timerId = fixture.Add("running", time.GetUtcNow().AddSeconds(1), TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("running", cancellationToken);
        fixture.Destroy(timerId);

        TimerCallbackLog.ReleaseBlocked();
        time.Advance(TimeSpan.FromSeconds(3));
        await Task.Delay(50, cancellationToken);

        Assert.Equal(["running"], TimerCallbackLog.Values);
    }

    [Fact]
    public async Task One_shot_timer_expires_after_successful_dispatch()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        var timerId = fixture.Add("once", time.GetUtcNow().AddSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForCountAsync(1, cancellationToken);

        Assert.False(fixture.Contains(timerId));
    }

    [Fact]
    public async Task Period_is_measured_from_actual_start_and_includes_callback_duration()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "cadence";
        fixture.Add("cadence", time.GetUtcNow().AddSeconds(1), TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromMilliseconds(1250));
        await TimerCallbackLog.WaitForValueAsync("cadence", cancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(250));
        TimerCallbackLog.ReleaseBlocked();
        await Task.Delay(30, cancellationToken);
        time.Advance(TimeSpan.FromMilliseconds(500));
        await Task.Delay(30, cancellationToken);
        Assert.Single(TimerCallbackLog.Values);
        time.Advance(TimeSpan.FromMilliseconds(250));
        await TimerCallbackLog.WaitForCountAsync(2, cancellationToken);
        Assert.Equal(["cadence", "cadence"], TimerCallbackLog.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Callback_failure_is_reported_without_retrying_the_same_execution(bool periodic)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        var timer = fixture.Add("fail", time.GetUtcNow(), periodic ? TimeSpan.FromSeconds(1) : null);
        await TimerCallbackLog.WaitForCountAsync(1, cancellationToken);
        await Task.Delay(30, cancellationToken);
        Assert.Single(fixture.Observer.Failed);
        Assert.Single(TimerCallbackLog.Values);
        Assert.Equal(periodic, fixture.Contains(timer));
        time.Advance(TimeSpan.FromSeconds(1));
        if (periodic) await TimerCallbackLog.WaitForCountAsync(2, cancellationToken);
        await Task.Delay(30, cancellationToken);
        Assert.Equal(periodic ? 2 : 1, fixture.Observer.Failed.Count);
        Assert.Equal(periodic ? 2 : 1, TimerCallbackLog.Values.Count);
    }

    [Fact]
    public async Task Periodic_timer_reschedules_after_callback_completes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        fixture.Add("periodic", time.GetUtcNow().AddSeconds(1), TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForCountAsync(1, cancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForCountAsync(2, cancellationToken);

        Assert.Equal(["periodic", "periodic"], TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Periodic_timer_does_not_create_catch_up_storm_while_pending()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "slow";
        fixture.Add("slow", time.GetUtcNow().AddSeconds(1), TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("slow", cancellationToken);
        time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(30, cancellationToken);
        Assert.Equal(["slow"], TimerCallbackLog.Values);
        TimerCallbackLog.ReleaseBlocked();
        await TimerCallbackLog.WaitForCountAsync(2, cancellationToken);
        Assert.Equal(["slow", "slow"], TimerCallbackLog.Values);
        Assert.Equal(0, fixture.Observer.SkippedDueSlots);
    }

    [Fact]
    public async Task Periodic_pending_callback_is_retained_without_accumulating_ticks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(
            time,
            options: new LakonaTimerOptions { DispatchQueueCapacity = 8 });
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "running";

        fixture.Add("running", time.GetUtcNow().AddSeconds(1));
        fixture.Add("periodic-queued", time.GetUtcNow().AddSeconds(2), TimeSpan.FromSeconds(1));
        time.Advance(TimeSpan.FromSeconds(2));
        await TimerCallbackLog.WaitForValueAsync("running", cancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(30, cancellationToken);

        TimerCallbackLog.ReleaseBlocked();
        await TimerCallbackLog.WaitForValueAsync("periodic-queued", cancellationToken);

        Assert.Contains("periodic-queued", TimerCallbackLog.Values);
        Assert.Equal(0, fixture.Observer.SkippedDueSlots);
    }

    [Fact]
    public async Task Periodic_timer_does_not_dispatch_historical_slots_after_large_time_jump()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        var observer = new RecordingTimerSchedulerObserver { BlockQueued = true };
        await using var fixture = SchedulerFixture.Create(time, observer: observer);
        await fixture.StartAsync(cancellationToken);
        fixture.Add("jump", time.GetUtcNow().AddSeconds(1), TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromSeconds(100));
        try
        {
            await observer.WaitForQueuedAsync(cancellationToken);
            await TimerCallbackLog.WaitForValueAsync("jump", cancellationToken);
            observer.ReleaseQueued();
            await Task.Delay(50, cancellationToken);
        }
        finally
        {
            observer.ReleaseQueued();
        }

        Assert.Equal(["jump"], TimerCallbackLog.Values);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Full_dispatch_queue_retains_accepted_timer_until_delivered(bool periodic)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-09-14T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time,
            options: new LakonaTimerOptions { DispatchQueueCapacity = 1 },
            runtimeAccessorFactory: snapshot => new BlockingRuntimeAccessor(snapshot));
        var accessor = (BlockingRuntimeAccessor)fixture.RuntimeAccessor;
        await fixture.StartAsync(cancellationToken);
        TimerId timer;
        try
        {
            // Hold the reader inside its first dispatch. The second item fills the
            // only slot, so the third must wait regardless of worker start order.
            fixture.Add("running", time.GetUtcNow());
            await accessor.WaitForAcquireStartedAsync(cancellationToken);
            fixture.Add("queued", time.GetUtcNow());
            timer = fixture.Add("deferred", time.GetUtcNow().AddSeconds(1),
                periodic ? TimeSpan.FromSeconds(5) : null);
            time.Advance(TimeSpan.FromSeconds(1));
            await fixture.Observer.WaitForQueueFullAsync(cancellationToken);
            Assert.Equal(timer, Assert.Single(fixture.Observer.QueueFull).TimerId);
            Assert.True(fixture.Contains(timer));
            Assert.Empty(fixture.Observer.Skipped);
            Assert.Empty(TimerCallbackLog.Values);
        }
        finally { accessor.ReleaseAcquire(); }

        await TimerCallbackLog.WaitForValueAsync("deferred", cancellationToken);
        Assert.Equal(["running", "queued", "deferred"], TimerCallbackLog.Values);
        // The log records entry into the callback, before registration cleanup.
        if (periodic)
            await time.WaitForDeadlineAsync(time.GetUtcNow().AddSeconds(5), cancellationToken);
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (fixture.Contains(timer)) await Task.Delay(1, timeout.Token);
        }
        Assert.Equal(periodic, fixture.Contains(timer));
        Assert.Empty(fixture.Observer.Failed);
    }

    [Fact]
    public async Task Timer_callback_can_create_timer_inside_active_execution_scope()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        fixture.Add("create-child", time.GetUtcNow().AddSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("create-child", cancellationToken);
        // Recording the parent precedes child registration. Wait until the scheduler
        // has armed the child's deadline before advancing the manual clock again.
        await time.WaitForDeadlineAsync(time.GetUtcNow().AddSeconds(1), cancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("child", cancellationToken);

        Assert.Equal(["create-child", "child"], TimerCallbackLog.Values);
    }

    [Fact]
    public async Task Scheduler_backed_backend_uses_injected_time_provider_for_due_time()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2000-01-01T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        using var lease = fixture.RuntimeAccessor.AcquireCurrent();
        using (LakonaTimerExecutionScope.Enter(fixture.Backend, lease))
        {
            await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                TimerCallbackTarget.Entry,
                TimeSpan.FromSeconds(1),
                new TimerArgs("from-backend"),
                cancellationToken);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("from-backend", cancellationToken);
    }

    [Fact]
    public async Task Creating_timer_rejects_when_process_capacity_is_full()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        using var metrics = new TimerMetricCollector();
        await using var fixture = SchedulerFixture.Create(
            time,
            options: new LakonaTimerOptions
            {
                DispatchQueueCapacity = 8,
                MaxActiveTimers = 2
            });
        using var lease = fixture.RuntimeAccessor.AcquireCurrent();
        using (LakonaTimerExecutionScope.Enter(fixture.Backend, lease))
        {
            await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                TimerCallbackTarget.Entry,
                TimeSpan.FromDays(1),
                new TimerArgs("first"),
                CancellationToken.None);
            await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                TimerCallbackTarget.Entry,
                TimeSpan.FromDays(1),
                new TimerArgs("second"),
                CancellationToken.None);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                    TimerCallbackTarget.Entry,
                    TimeSpan.FromDays(1),
                    new TimerArgs("rejected"),
                    CancellationToken.None));

            Assert.Contains("maximum active timer capacity of 2", exception.Message, StringComparison.Ordinal);
            Assert.Equal(1, metrics.Observe()["lakona.game.timer.capacity.rejected"]);
        }
    }

    [Fact]
    public async Task Destroyed_far_future_timers_are_compacted_from_diagnostic_population()
    {
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        using var metrics = new TimerMetricCollector();
        await using var fixture = SchedulerFixture.Create(time);
        using var lease = fixture.RuntimeAccessor.AcquireCurrent();
        using (LakonaTimerExecutionScope.Enter(fixture.Backend, lease))
        {
            await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                TimerCallbackTarget.Entry,
                TimeSpan.FromDays(1),
                new TimerArgs("retained"),
                CancellationToken.None);
            for (var index = 0; index < 1_024; index++)
            {
                var timerId = await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                    TimerCallbackTarget.Entry,
                    TimeSpan.FromDays(365),
                    new TimerArgs($"discarded-{index}"),
                    CancellationToken.None);
                fixture.Scheduler.Destroy(timerId);
            }
        }

        var population = metrics.Observe();

        Assert.Equal(1, population["lakona.game.timer.active"]);
        Assert.Equal(1, population["lakona.game.timer.heap.entries"]);
        Assert.Equal(0, population["lakona.game.timer.heap.stale"]);

        await fixture.StartAsync(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromDays(1));
        await TimerCallbackLog.WaitForValueAsync("retained", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Shutdown_waits_for_running_callbacks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(time);
        await fixture.StartAsync(cancellationToken);
        TimerCallbackLog.BlockValue = "shutdown";
        fixture.Add("shutdown", time.GetUtcNow().AddSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForValueAsync("shutdown", cancellationToken);
        var stopTask = fixture.StopAsync(cancellationToken);

        Assert.False(stopTask.IsCompleted);
        TimerCallbackLog.ReleaseBlocked();
        await stopTask;
    }

    [Fact]
    public async Task Dispose_after_stop_is_idempotent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = new ServiceCollection()
            .AddLogging()
            .AddLakonaTimers()
            .BuildServiceProvider();
        var hosted = services
            .GetServices<IHostedService>()
            .Single(service => service is LakonaTimerScheduler);

        await hosted.StartAsync(cancellationToken);
        await hosted.StopAsync(cancellationToken);
        var exception = await Record.ExceptionAsync(async () => await services.DisposeAsync());

        Assert.Null(exception);
    }

    [Fact]
    public async Task Ten_thousand_timers_share_one_scheduler_loop()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualTimeProvider(DateTimeOffset.Parse("2026-06-30T00:00:00Z"));
        await using var fixture = SchedulerFixture.Create(
            time,
            options: new LakonaTimerOptions { DispatchQueueCapacity = 10_000 });
        await fixture.StartAsync(cancellationToken);

        for (var index = 0; index < 10_000; index++)
        {
            fixture.Add(index.ToString(System.Globalization.CultureInfo.InvariantCulture), time.GetUtcNow().AddSeconds(1));
        }

        time.Advance(TimeSpan.FromSeconds(1));
        await TimerCallbackLog.WaitForCountAsync(10_000, cancellationToken);

        Assert.Equal(1, fixture.SchedulerLoopCount);
        Assert.True(TimerCallbackLog.MaxConcurrent <= 16);
    }

    private sealed class SchedulerFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly IHotfixRuntimeAccessor runtimeAccessor;
        private readonly LakonaTimerArgsSerializer serializer = new();
        private readonly Lakona.Game.Server.Actors.ActorTimerOwner owner = TestTimer.CreateOwner();

        private SchedulerFixture(
            ServiceProvider services,
            IHotfixRuntimeAccessor runtimeAccessor,
            LakonaTimerScheduler scheduler,
            LakonaTimerBackend backend,
            RecordingTimerSchedulerObserver observer)
        {
            this.services = services;
            this.runtimeAccessor = runtimeAccessor;
            Scheduler = scheduler;
            Backend = backend;
            Observer = observer;
        }

        public LakonaTimerScheduler Scheduler { get; }

        public LakonaTimerBackend Backend { get; }

        public RecordingTimerSchedulerObserver Observer { get; }

        public int SchedulerLoopCount => Scheduler.LoopCount;

        public IHotfixRuntimeAccessor RuntimeAccessor => runtimeAccessor;

        public static SchedulerFixture Create(
            TimeProvider time,
            LakonaTimerOptions? options = null,
            Func<HotfixRuntimeSnapshot, IHotfixRuntimeAccessor>? runtimeAccessorFactory = null,
            RecordingTimerSchedulerObserver? observer = null,
            IHostApplicationLifetime? lifetime = null,
            ILogger<LakonaTimerScheduler>? logger = null)
        {
            observer ??= new RecordingTimerSchedulerObserver();
            var services = new ServiceCollection().BuildServiceProvider();
            var callbackMethod = typeof(TimerCallbackTarget).GetMethod(nameof(TimerCallbackTarget.TickAsync))!;
            var methodKey = $"timer:{HotfixActorApiMetadata.CreateTypeIdentity(typeof(TimerCallbackTarget))}|method:{callbackMethod.Name}|args:{HotfixActorApiMetadata.CreateTypeIdentity(typeof(TimerArgs))}";
            var table = new HotfixDispatchTable(
                1,
                Array.Empty<HotfixMethodBinding>(),
                Array.Empty<HotfixServiceMethodBinding>(),
                Array.Empty<HotfixActorMethodDescriptor>(),
                Array.Empty<HotfixActorLifecycleDescriptor>(),
                [new HotfixTimerMethodDescriptor(methodKey, typeof(TimerCallbackTarget), typeof(TimerArgs), callbackMethod)]);
            table.ValidateModuleActivation(services);
            var snapshot = new HotfixRuntimeSnapshot(
                new HotfixServiceInvoker(table),
                services,
                table,
                services,
                typeof(TimerCallbackTarget).Assembly,
                loadContext: null,
                sourceVersion: null,
                sourcePath: null,
                ownsRuntimeResources: false,
                onRetired: null);
            var runtimeAccessor = runtimeAccessorFactory?.Invoke(snapshot) ?? new FixedRuntimeAccessor(snapshot);
            var scheduler = new LakonaTimerScheduler(
                runtimeAccessor,
                time,
                options ?? new LakonaTimerOptions { DispatchQueueCapacity = 1024 },
                observer,
                logger ?? NullLogger<LakonaTimerScheduler>.Instance,
                lifetime);
            var backend = new LakonaTimerBackend(scheduler);
            return new SchedulerFixture(services, runtimeAccessor, scheduler, backend, observer);
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Scheduler.StartAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Scheduler.StopAsync(cancellationToken);
        }

        public TimerId Add(string value, DateTimeOffset dueAtUtc, TimeSpan? period = null)
        {
            var timerId = TimerId.FromGuid(Guid.NewGuid());
            var serialized = serializer.Serialize(new TimerArgs(value));
            Scheduler.Add(TestTimer.WithOwner(new LakonaTimerDescriptor(
                timerId,
                typeof(TimerCallbackTarget).Assembly.GetName().Name!,
                typeof(TimerCallbackTarget).FullName!,
                nameof(TimerCallbackTarget.TickAsync),
                serialized.ArgsAssemblyName,
                serialized.ArgsFullName,
                serialized.SerializerId,
                serialized.JsonPayload,
                dueAtUtc,
                period,
                runtimeAccessor.Current.DispatchTable!.Version), owner), dueAtUtc - Scheduler.GetUtcNow());
            return timerId;
        }

        public void Destroy(TimerId timerId)
        {
            Scheduler.Destroy(timerId);
        }

        public bool Contains(TimerId timerId)
        {
            return Scheduler.Contains(timerId);
        }

        public async ValueTask DisposeAsync()
        {
            try { await Scheduler.DisposeAsync().ConfigureAwait(false); }
            finally { await services.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private sealed class FixedRuntimeAccessor(HotfixRuntimeSnapshot current) : IHotfixRuntimeAccessor
    {
        public HotfixRuntimeSnapshot Current { get; } = current;

        public HotfixRuntimeSnapshotLease AcquireCurrent()
        {
            return Current.AcquireLease();
        }
    }

    private sealed class TimerMetricCollector : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly Dictionary<string, long> measurements = new(StringComparer.Ordinal);

        public TimerMetricCollector()
        {
            listener.InstrumentPublished = (instrument, currentListener) =>
            {
                if (instrument.Meter.Name == LakonaTimerDiagnostics.MeterName)
                {
                    currentListener.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
                measurements[instrument.Name] = measurement);
            listener.Start();
        }

        public IReadOnlyDictionary<string, long> Observe()
        {
            listener.RecordObservableInstruments();
            return measurements;
        }

        public void Dispose()
        {
            listener.Dispose();
        }
    }

    private sealed class BlockingRuntimeAccessor(HotfixRuntimeSnapshot current) : IHotfixRuntimeAccessor
    {
        private readonly TaskCompletionSource acquireStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseAcquire =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HotfixRuntimeSnapshot Current { get; } = current;

        public HotfixRuntimeSnapshotLease AcquireCurrent()
        {
            acquireStarted.TrySetResult();
            releaseAcquire.Task.GetAwaiter().GetResult();
            return Current.AcquireLease();
        }

        public async Task WaitForAcquireStartedAsync(CancellationToken cancellationToken)
        {
            await acquireStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        public void ReleaseAcquire()
        {
            releaseAcquire.TrySetResult();
        }
    }

    private sealed class RecordingTimerSchedulerObserver : ILakonaTimerSchedulerObserver
    {
        public int StaleHeapEntries { get; private set; }

        public int SkippedDueSlots { get; private set; }

        public IReadOnlyList<LakonaTimerDispatchObservation> QueueFull
        {
            get
            {
                lock (queueFull)
                {
                    return queueFull.ToArray();
                }
            }
        }

        public IReadOnlyList<LakonaTimerDispatchObservation> Skipped
        {
            get
            {
                lock (skipped)
                {
                    return skipped.ToArray();
                }
            }
        }

        public IReadOnlyList<LakonaTimerDispatchObservation> Failed
        {
            get
            {
                lock (failed)
                {
                    return failed.ToArray();
                }
            }
        }

        private readonly List<LakonaTimerDispatchObservation> queueFull = [];
        private readonly List<LakonaTimerDispatchObservation> skipped = [];
        private readonly List<LakonaTimerDispatchObservation> failed = [];
        private readonly TaskCompletionSource queueFullRecorded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource skippedRecorded =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource queuedEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseQueued =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool BlockQueued { get; init; }

        public void OnDispatchQueued(LakonaTimerDispatchObservation observation)
        {
            if (!BlockQueued)
            {
                return;
            }

            queuedEntered.TrySetResult();
            releaseQueued.Task.GetAwaiter().GetResult();
        }

        public void OnDispatchQueueFull(LakonaTimerDispatchObservation observation)
        {
            lock (queueFull)
            {
                queueFull.Add(observation);
            }

            queueFullRecorded.TrySetResult();
        }

        public void OnDispatchSkipped(LakonaTimerDispatchObservation observation)
        {
            lock (skipped)
            {
                skipped.Add(observation);
            }

            SkippedDueSlots++;
            skippedRecorded.TrySetResult();
        }

        public void OnDispatchStarted(LakonaTimerDispatchObservation observation)
        {
        }

        public void OnDispatchFailed(LakonaTimerDispatchObservation observation, Exception exception)
        {
            lock (failed)
            {
                failed.Add(observation);
            }
        }

        public void OnDispatchCompleted(LakonaTimerDispatchObservation observation)
        {
        }

        public void OnStaleHeapEntry(LakonaTimerHeapObservation observation)
        {
            StaleHeapEntries++;
        }

        public async Task WaitForQueueFullAsync(CancellationToken cancellationToken)
        {
            await queueFullRecorded.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task WaitForQueuedAsync(CancellationToken cancellationToken)
        {
            await queuedEntered.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task WaitForSkippedAsync(CancellationToken cancellationToken)
        {
            await skippedRecorded.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        public void ReleaseQueued()
        {
            releaseQueued.TrySetResult();
        }
    }

    internal sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private readonly ConcurrentDictionary<int, TaskCompletionSource> timerCreationStarted = [];
        private readonly ConcurrentDictionary<int, TaskCompletionSource> releaseTimerCreation = [];
        private readonly ConcurrentDictionary<int, TaskCompletionSource> timerCreated = [];
        private DateTimeOffset utcNow = initialUtcNow;
        private long timestamp;
        private int blockedTimerCreationCount;
        private int timerCreationCount;
        private TaskCompletionSource timersChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int blockNextDisposal;
        private readonly TaskCompletionSource disposalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseDisposal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActiveTimerCount { get { lock (gate) return timers.Count; } }

        public void BlockNextTimerDisposal() => Interlocked.Exchange(ref blockNextDisposal, 1);
        public Task WaitForTimerDisposalAsync(CancellationToken ct) => disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        public void ReleaseTimerDisposal() => releaseDisposal.TrySetResult();

        private void BeforeTimerDisposal()
        {
            if (Interlocked.Exchange(ref blockNextDisposal, 0) == 0) return;
            disposalStarted.TrySetResult();
            releaseDisposal.Task.GetAwaiter().GetResult();
        }

        public async Task WaitForArmingToSettleAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            int count;
            do
            {
                count = TimerCreationCount;
                await Task.Delay(50, timeout.Token);
            } while (count != TimerCreationCount);
        }


        public async Task WaitForDeadlineAsync(DateTimeOffset deadline, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task changed;
                lock (gate)
                {
                    var target = checked(timestamp + (deadline - utcNow).Ticks);
                    if (timers.Any(timer => timer.DueTimestamp == target)) return;
                    changed = timersChanged.Task;
                }
                await changed.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
        }

        public int TimerCreationCount => Volatile.Read(ref timerCreationCount);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        private TimeSpan nextJump;

        public void JumpAfterNextUtcRead(TimeSpan offset)
        {
            lock (gate) nextJump = offset;
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                var current = utcNow;
                utcNow += nextJump;
                nextJump = default;
                return current;
            }
        }

        public override long GetTimestamp()
        {
            lock (gate)
            {
                return timestamp;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var creationNumber = Interlocked.Increment(ref timerCreationCount);
            if (creationNumber <= Volatile.Read(ref blockedTimerCreationCount))
            {
                GetTimerCreationSignal(timerCreationStarted, creationNumber).TrySetResult();
                GetTimerCreationSignal(releaseTimerCreation, creationNumber).Task.GetAwaiter().GetResult();
            }

            var timer = new ManualTimer(this, callback, state, dueTime, period);
            lock (gate)
            {
                timers.Add(timer);
                timersChanged.TrySetResult();
                timersChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            GetTimerCreationSignal(timerCreated, creationNumber).TrySetResult();

            return timer;
        }

        public void BlockNextTimerCreation()
        {
            BlockNextTimerCreations(1);
        }

        public void BlockNextTimerCreations(int count)
        {
            Interlocked.Exchange(ref blockedTimerCreationCount, count);
        }

        public async Task WaitForTimerCreationAsync(CancellationToken cancellationToken)
        {
            await WaitForTimerCreationAsync(1, cancellationToken).ConfigureAwait(false);
        }

        public async Task WaitForTimerCreationAsync(int creationNumber, CancellationToken cancellationToken)
        {
            await GetTimerCreationSignal(timerCreationStarted, creationNumber).Task
                .WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        public void ReleaseTimerCreation()
        {
            ReleaseTimerCreation(1);
        }

        public void ReleaseTimerCreation(int creationNumber)
        {
            GetTimerCreationSignal(releaseTimerCreation, creationNumber).TrySetResult();
        }

        public async Task WaitForTimerCreatedAsync(CancellationToken cancellationToken)
        {
            await WaitForTimerCreatedAsync(1, cancellationToken).ConfigureAwait(false);
        }

        public async Task WaitForTimerCreatedAsync(int creationNumber, CancellationToken cancellationToken)
        {
            await GetTimerCreationSignal(timerCreated, creationNumber).Task
                .WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)
                .ConfigureAwait(false);
        }

        private static TaskCompletionSource GetTimerCreationSignal(
            ConcurrentDictionary<int, TaskCompletionSource> signals,
            int creationNumber)
        {
            return signals.GetOrAdd(
                creationNumber,
                static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        public void Advance(TimeSpan amount)
        {
            ManualTimer[] due;
            lock (gate)
            {
                utcNow = utcNow.Add(amount);
                timestamp = checked(timestamp + amount.Ticks);
                due = timers.Where(timer => timer.IsDue(timestamp)).ToArray();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public void AdvanceMonotonic(TimeSpan amount)
        {
            ManualTimer[] due;
            lock (gate)
            {
                timestamp = checked(timestamp + amount.Ticks);
                due = timers.Where(timer => timer.IsDue(timestamp)).ToArray();
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public void JumpUtc(TimeSpan amount)
        {
            lock (gate)
            {
                utcNow = utcNow.Add(amount);
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (gate)
            {
                timers.Remove(timer);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider owner;
            private readonly TimerCallback callback;
            private readonly object? state;
            private TimeSpan period;
            private long dueTimestamp;
            internal long DueTimestamp => dueTimestamp;
            private bool disposed;

            public ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                this.owner = owner;
                this.callback = callback;
                this.state = state;
                this.period = period;
                dueTimestamp = checked(owner.GetTimestamp() + dueTime.Ticks);
            }

            public bool IsDue(long nowTimestamp)
            {
                return !disposed && nowTimestamp >= dueTimestamp;
            }

            public void Fire()
            {
                if (disposed)
                {
                    return;
                }

                if (period == Timeout.InfiniteTimeSpan)
                {
                    disposed = true;
                    owner.Remove(this);
                }
                else
                {
                    dueTimestamp = checked(owner.GetTimestamp() + period.Ticks);
                }

                ThreadPool.QueueUserWorkItem(_ => callback(state), state, preferLocal: false);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed)
                {
                    return false;
                }

                this.period = period;
                dueTimestamp = checked(owner.GetTimestamp() + dueTime.Ticks);
                return true;
            }

            public void Dispose()
            {
                owner.BeforeTimerDisposal();
                disposed = true;
                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return default;
            }
        }
    }

    public sealed record TimerArgs(string Value);

    public sealed class TimerCallbackTarget
    {
        public static TestTimerEntry<TimerArgs> Entry { get; } = new(
            typeof(TimerCallbackTarget).FullName!,
            nameof(TickAsync),
            HotfixActorApiMetadata.CreateMethodId(
                $"timer:{HotfixActorApiMetadata.CreateTypeIdentity(typeof(TimerCallbackTarget))}|method:{nameof(TickAsync)}|args:{HotfixActorApiMetadata.CreateTypeIdentity(typeof(TimerArgs))}"));

        [global::Lakona.Game.Server.Hotfix.Abstractions.ActorTimer]

        public async ValueTask TickAsync(global::Lakona.Game.Server.Actors.Actor timerOwner, TimerTick<TimerArgs> tick)
        {
            await TimerCallbackLog.RecordAsync(tick).ConfigureAwait(false);
            if (tick.Args.Value == "fail") throw new InvalidOperationException("Expected callback failure.");
            if (string.Equals(tick.Args.Value, "create-child", StringComparison.Ordinal))
            {
                await global::Lakona.Game.Server.TestingSupport.TestTimer.CreateOnceTimerAsync(
                    Entry,
                    TimeSpan.FromSeconds(1),
                    new TimerArgs("child"),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static class TimerCallbackLog
    {
        private static readonly object Sync = new();
        private static readonly List<string> ValueList = [];
        private static TaskCompletionSource? valuesChanged;
        private static TaskCompletionSource? releaseBlocked;
        private static int active;

        public static string? BlockValue { get; set; }


        public static int MaxConcurrent { get; private set; }

        public static IReadOnlyList<string> Values
        {
            get
            {
                lock (Sync)
                {
                    return ValueList.ToArray();
                }
            }
        }

        public static async ValueTask RecordAsync(TimerTick<TimerArgs> tick)
        {
            var currentActive = Interlocked.Increment(ref active);
            lock (Sync)
            {
                MaxConcurrent = Math.Max(MaxConcurrent, currentActive);
                if (string.Equals(BlockValue, tick.Args.Value, StringComparison.Ordinal))
                    releaseBlocked ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                ValueList.Add(tick.Args.Value);
                valuesChanged?.TrySetResult();
                valuesChanged = null;
            }

            try
            {
                if (string.Equals(BlockValue, tick.Args.Value, StringComparison.Ordinal))
                {
                    TaskCompletionSource release;
                    lock (Sync)
                    {
                        releaseBlocked ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        release = releaseBlocked;
                    }

                    await release.Task.WaitAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        public static Task WaitForCountAsync(int count, CancellationToken cancellationToken)
        {
            return WaitUntilAsync(() => ValueList.Count >= count, cancellationToken);
        }

        public static Task WaitForValueAsync(string value, CancellationToken cancellationToken)
        {
            return WaitUntilAsync(() => ValueList.Contains(value, StringComparer.Ordinal), cancellationToken);
        }

        public static void ReleaseBlocked()
        {
            lock (Sync)
            {
                releaseBlocked?.TrySetResult();
            }
        }

        public static void Reset()
        {
            lock (Sync)
            {
                ValueList.Clear();
                BlockValue = null;
                releaseBlocked = null;
                MaxConcurrent = 0;
                active = 0;
            }
        }

        private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (true)
            {
                Task changed;
                lock (Sync)
                {
                    if (predicate())
                    {
                        return;
                    }
                    valuesChanged ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    changed = valuesChanged.Task;
                }

                await changed.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
    }
}
