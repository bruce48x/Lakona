using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class HandshakePolicyTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Long = TimeSpan.FromDays(60);

    [Fact]
    public async Task Native_timers_accept_long_delays_and_can_be_disarmed()
    {
        using var delay = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        var pending = RpcClientScheduler.Default.DelayAsync(Long, delay.Token);
        Assert.False(pending.IsCompleted);
        using (RpcClientScheduler.Default.CancelAfter(timeout, Long))
            Assert.False(timeout.IsCancellationRequested);
        delay.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Native_client_still_sends_heartbeats_with_a_long_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new GameClientTestTransport { HeartbeatInterval = TimeSpan.FromMilliseconds(10), HeartbeatTimeout = Long };
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer()));
        await client.ConnectAsync(ct);
        await peer.HeartbeatEntered.Task.WaitAsync(Guard, ct);
        Assert.Equal(LakonaGameConnectionState.Connected, client.ConnectionState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_duration_outside_the_UTC_range_fails_the_handshake(bool window)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new GameClientTestTransport
        {
            ResumeWindow = window ? TimeSpan.MaxValue : Long,
            HeartbeatTimeout = window ? Long : TimeSpan.MaxValue
        };
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(peer, new IntegerSerializer()));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.ConnectAsync(ct).AsTask());
        Assert.Equal(ClientConnectionFailureKind.HandshakeFailed, client.Snapshot.Failure?.Kind);
        Assert.Equal(TimeSpan.FromMinutes(1), client.SessionResumeWindow);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_published_window_applies_to_the_next_disconnect_or_fails_closed_on_clock_overflow(bool overflow)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport();
        var second = new GameClientTestTransport { ResumeWindow = Long };
        var scheduler = new ControlledRecoveryScheduler();
        var peers = new Queue<GameClientTestTransport>([first, second]);
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler });
        var recovered = GameClientTestTransport.Signal();
        var stopped = GameClientTestTransport.Signal();
        client.Disconnected += _ => stopped.TrySetResult();
        client.ConnectionStateChanged += change =>
        {
            if (change.PreviousState == LakonaGameConnectionState.Reconnecting &&
                change.CurrentState == LakonaGameConnectionState.Connected) recovered.TrySetResult();
        };
        await client.ConnectAsync(ct);
        first.EstablishSession();
        await first.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        first.Disconnect();
        await scheduler.Waiting.Task.WaitAsync(Guard, ct);
        Assert.Equal(first.ResumeWindow, await scheduler.DeadlineEntries.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
        scheduler.Step();
        await recovered.Task.WaitAsync(Guard, ct);
        if (overflow) scheduler.Now = DateTimeOffset.MaxValue - TimeSpan.FromSeconds(1);
        second.Disconnect();
        if (overflow)
        {
            await stopped.Task.WaitAsync(Guard, ct);
            Assert.Equal(ClientSessionPhase.ConnectionFailed, client.Snapshot.Phase);
            Assert.Equal(1, scheduler.DelayCount);
        }
        else
        {
            Assert.Equal(Long, await scheduler.DeadlineEntries.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
            scheduler.Now += Long;
            await stopped.Task.WaitAsync(Guard, ct);
            Assert.Equal(ClientSessionPhase.StateLost, client.Snapshot.Phase);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("reject")]
    [InlineData("expire")]
    public async Task Only_a_published_replacement_changes_the_public_window(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new GameClientTestTransport { ResumeWindow = TimeSpan.FromSeconds(20) };
        var second = new GameClientTestTransport
        {
            ResumeWindow = Long, HeartbeatTimeout = Long, HeartbeatRelease = GameClientTestTransport.Signal(),
            HeartbeatReplyStatus = mode == "reject" ? GameHeartbeatStatus.Terminated : GameHeartbeatStatus.Ok
        };
        var scheduler = new ControlledRecoveryScheduler();
        var peers = new Queue<GameClientTestTransport>([first, second]);
        await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
            () => peers.Dequeue(), new IntegerSerializer()) { RecoveryScheduler = scheduler });
        var decided = GameClientTestTransport.Signal();
        client.ConnectionStateChanged += change =>
        {
            if (change.PreviousState == LakonaGameConnectionState.Reconnecting &&
                change.CurrentState is LakonaGameConnectionState.Connected or LakonaGameConnectionState.Disconnected)
                decided.TrySetResult();
        };
        await client.ConnectAsync(ct);
        first.EstablishSession();
        await first.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
        first.Disconnect();
        await scheduler.Waiting.Task.WaitAsync(Guard, ct);
        scheduler.Step();
        try
        {
            await second.HeartbeatEntered.Task.WaitAsync(Guard, ct);
            Assert.Equal(first.ResumeWindow, client.SessionResumeWindow);
            if (mode == "expire") scheduler.Now += first.ResumeWindow;
            else second.HeartbeatRelease.TrySetResult();
            await decided.Task.WaitAsync(Guard, ct);
            Assert.Equal(mode == "success" ? Long : first.ResumeWindow, client.SessionResumeWindow);
            Assert.Equal(mode switch
            {
                "success" => ClientSessionPhase.Active,
                "reject" => ClientSessionPhase.Terminated,
                _ => ClientSessionPhase.StateLost
            }, client.Snapshot.Phase);
        }
        finally { second.HeartbeatRelease.TrySetResult(); }
    }
}
