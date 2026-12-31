using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Server;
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

    private static GameHandshakeConnectionAdmissionGate Gate(GameHandshakeConnectionStateRegistry states, TimeSpan timeout) =>
        new(states, new LakonaGameEndpointConnectionLimitsOptions
        {
            HandshakeTimeout = timeout,
            MaxPendingHandshakes = 1
        }, NullLogger.Instance);
}
