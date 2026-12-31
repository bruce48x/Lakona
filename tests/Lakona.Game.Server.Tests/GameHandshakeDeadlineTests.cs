using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Sessions;
using Lakona.Game.Server.Tests.Testing;
using Lakona.Rpc.Server;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class GameHandshakeDeadlineTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    [Fact]
    public async Task Long_handshake_uses_the_remaining_monotonic_time_after_each_bounded_delay()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock();
        var timeout = TimeSpan.FromDays(60);
        var states = new GameHandshakeConnectionStateRegistry(clock);
        var gate = Gate(states, timeout);
        var first = await gate.EvaluateAsync(new("first", "a"), ct);
        await using var lease = Assert.IsType<GameHandshakeConnectionLease>(first.Lease);
        Assert.True(first.IsAllowed);
        var timer = await clock.NextAsync(ct);
        Assert.Equal(MaximumDelay, timer.Delay);
        var elapsed = timer.Delay + TimeSpan.FromSeconds(3);
        clock.Advance(elapsed);
        timer.Fire();
        var next = await clock.NextAsync(ct);
        Assert.Equal(timeout - elapsed, next.Delay);
        Assert.False(first.SessionCancellation.IsCancellationRequested);
        Assert.False((await gate.EvaluateAsync(new("second", "b"), ct)).IsAllowed);

        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = first.SessionCancellation.Register(() => cancelled.TrySetResult());
        clock.Advance(next.Delay);
        next.Fire();
        await cancelled.Task.WaitAsync(Guard, ct);
        Assert.False(states.MarkComplete("first"));
        var second = await gate.EvaluateAsync(new("second", "b"), ct);
        await using var replacement = Assert.IsType<GameHandshakeConnectionLease>(second.Lease);
        Assert.True(states.MarkComplete("second"));
    }

    [Theory]
    [InlineData(1L, 1L)]
    [InlineData(10001L, 2L)]
    [InlineData(42949672940000L, 4294967294L)]
    [InlineData(42949672940001L, 4294967294L)]
    [InlineData(long.MaxValue, 4294967294L)]
    public async Task A_positive_timeout_never_rounds_to_zero_or_exceeds_one_timer(long ticks, long milliseconds)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock();
        var states = new GameHandshakeConnectionStateRegistry(clock);
        var result = await Gate(states, TimeSpan.FromTicks(ticks)).EvaluateAsync(new("c", "peer"), ct);
        await using var lease = Assert.IsType<GameHandshakeConnectionLease>(result.Lease);
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), (await clock.NextAsync(ct)).Delay);
        Assert.True(lease.MarkComplete());
        Assert.False(result.SessionCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task Registration_failure_rolls_back_the_identifier_and_the_only_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock { ScheduleError = new IOException("timer failed") };
        var states = new GameHandshakeConnectionStateRegistry(clock);
        var gate = Gate(states, TimeSpan.FromSeconds(10));
        var context = new RpcSessionAdmissionContext("reused", "peer");
        Assert.Same(clock.ScheduleError,
            await Record.ExceptionAsync(() => gate.EvaluateAsync(context, ct).AsTask()));
        Assert.False(states.TryClose("reused"));
        clock.ScheduleError = null;
        var accepted = await gate.EvaluateAsync(context, ct);
        await using var lease = Assert.IsType<GameHandshakeConnectionLease>(accepted.Lease);
        Assert.True(states.MarkComplete("reused"));
    }

    [Fact]
    public async Task Real_timer_accepts_a_long_handshake_and_releases_on_early_completion()
    {
        var ct = TestContext.Current.CancellationToken;
        var states = new GameHandshakeConnectionStateRegistry();
        var gate = Gate(states, TimeSpan.FromDays(60));
        var result = await gate.EvaluateAsync(new("c", "peer"), ct);
        await using var lease = Assert.IsType<GameHandshakeConnectionLease>(result.Lease);
        Assert.True(lease.MarkComplete());
        Assert.True(states.IsComplete("c"));
        Assert.False(result.SessionCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task Synchronous_expiry_never_hands_a_closed_lease_to_the_host()
    {
        var ct = TestContext.Current.CancellationToken;
        var states = new GameHandshakeConnectionStateRegistry(new AdvancingClock());
        var gate = Gate(states, TimeSpan.FromTicks(1));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await gate.EvaluateAsync(new("c", "peer"), ct);
            Assert.False(result.IsAllowed);
            Assert.Equal("HandshakeClosed", result.RejectionReason);
            Assert.Null(result.Lease);
            Assert.False(states.TryClose("c"));
        }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Increment(ref _ticks);
    }

    [Fact]
    public async Task Completing_after_the_deadline_loses_even_before_the_timer_callback_runs()
    {
        var clock = new ControlledDeadlineClock();
        var states = new GameHandshakeConnectionStateRegistry(clock);
        using var slots = new SemaphoreSlim(0, 1);
        var timeout = TimeSpan.FromSeconds(1);
        await using var lease = states.RegisterPending("c", timeout, slots, NullLogger.Instance);
        clock.Advance(timeout);
        Assert.False(states.MarkComplete("c"));
        Assert.True(lease.SessionCancellation.IsCancellationRequested);
        Assert.False(states.TryClose("c"));
        Assert.Equal(1, slots.CurrentCount);
    }

    [Fact]
    public async Task Rearm_failure_cancels_the_session_and_releases_the_slot_before_reporting_the_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock();
        var states = new GameHandshakeConnectionStateRegistry(clock);
        using var slots = new SemaphoreSlim(0, 1);
        var lease = states.RegisterPending("c", TimeSpan.FromDays(60), slots, NullLogger.Instance);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lease.SessionCancellation.Register(() => cancelled.TrySetResult());
        var timer = await clock.NextAsync(ct);
        clock.Advance(timer.Delay);
        clock.ScheduleError = new IOException("second timer failed");
        timer.Fire();
        await cancelled.Task.WaitAsync(Guard, ct);
        Assert.False(states.TryClose("c"));
        Assert.Equal(1, slots.CurrentCount);
        Assert.Same(clock.ScheduleError, await Record.ExceptionAsync(() => lease.DisposeAsync().AsTask()));
        Assert.Throws<ObjectDisposedException>(() => lease.SessionCancellation);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Timeout_cleanup_joins_all_callbacks_despite_diagnostic_or_notification_failures(
        bool failLogging, bool failCallback)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ControlledDeadlineClock();
        var logger = new ThrowingLogger<GameHandshakeConnectionLease>(LogLevel.Warning);
        var states = new GameHandshakeConnectionStateRegistry(clock);
        using var slots = new SemaphoreSlim(0, 1);
        var lease = states.RegisterPending("c", TimeSpan.FromSeconds(1), slots,
            failLogging ? logger : NullLogger.Instance);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackError = new IOException("session cancellation failed");
        var calls = 0;
        using var registration = lease.SessionCancellation.Register(() =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            if (failCallback) throw callbackError;
        });
        var timer = await clock.NextAsync(ct);
        clock.Advance(timer.Delay);
        Task first;
        Task second;
        try
        {
            timer.Fire();
            await entered.Task.WaitAsync(Guard, ct);
            Assert.True(lease.SessionCancellation.IsCancellationRequested);
            Assert.Equal(1, slots.CurrentCount);
            Assert.False(states.TryClose("c"));
            first = lease.DisposeAsync().AsTask();
            second = lease.DisposeAsync().AsTask();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var error = await Record.ExceptionAsync(() => first.WaitAsync(Guard, ct));
        Assert.NotNull(error);
        Assert.Same(error, await Record.ExceptionAsync(() => second.WaitAsync(Guard, ct)));
        var errors = new AggregateException(error).Flatten().InnerExceptions;
        if (failLogging) Assert.Contains(errors, ex => ex.Message == "Injected logger failure.");
        if (failCallback) Assert.Contains(callbackError, errors);
        Assert.Equal(failLogging ? 1 : 0, logger.Attempts);
        Assert.Equal(1, calls);
        Assert.Equal(1, slots.CurrentCount);
        Assert.Throws<ObjectDisposedException>(() => lease.SessionCancellation);
    }

    private static GameHandshakeConnectionAdmissionGate Gate(GameHandshakeConnectionStateRegistry states, TimeSpan timeout) =>
        new(states, new LakonaGameEndpointConnectionLimitsOptions
        {
            HandshakeTimeout = timeout,
            MaxPendingHandshakes = 1
        }, NullLogger.Instance);
}
