using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Tests;
using Xunit;

namespace Lakona.Game.Client.Tests;

public sealed class RecoveryAdmissionTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task FactoryOptionsTransferOneTransportPerLifecycleBeforeConnection()
    {
        var never = new GameClientTestTransport();
        var canceled = new GameClientTestTransport();
        var failed = new GameClientTestTransport { ConnectError = new IOException("failed") };
        var peers = new Queue<GameClientTestTransport>([never, canceled, failed]);
        var options = new LakonaGameClientOptions(() => peers.Dequeue(), new IntegerSerializer());
        await using var first = new LakonaGameClientLifecycle(options);
        await using var second = new LakonaGameClientLifecycle(options);
        await using var third = new LakonaGameClientLifecycle(options);
        await second.DisposeAsync();
        Assert.Equal(1, canceled.DisposeCount);
        Assert.Equal(0, never.DisposeCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.ConnectAsync(new CancellationToken(true)).AsTask());
        await first.DisposeAsync();
        await Assert.ThrowsAsync<IOException>(() => third.ConnectAsync(TestContext.Current.CancellationToken).AsTask());
        await third.DisposeAsync();
        Assert.False(canceled.ConnectEntered.Task.IsCompleted);
        Assert.False(never.ConnectEntered.Task.IsCompleted);
        Assert.True(failed.ConnectEntered.Task.IsCompleted);
        Assert.Equal(1, never.DisposeCount);
        Assert.Equal(1, canceled.DisposeCount);
        Assert.Equal(1, failed.DisposeCount);
    }

    [Fact]
    public async Task UnclaimedDirectTransportRemainsAvailableToItsOwner()
    {
        var peer = new GameClientTestTransport();
        var options = new LakonaGameClientOptions(peer, new IntegerSerializer());
        await new LakonaGameClientLifecycle(options).DisposeAsync();
        Assert.Equal(0, peer.DisposeCount);
        await using (var client = new LakonaGameClientLifecycle(options))
            await client.ConnectAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, peer.DisposeCount);
    }

    [Fact]
    public async Task A_new_session_after_a_terminal_notice_is_the_only_recovery_authority()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var core = new LakonaGameClientCore();
        await core.ApplyGameSessionEstablishedAsync(new GameSessionEstablished
        {
            SessionId = "old", ResumeTicket = "old-ticket"
        }, ct);
        var notice = new SessionTerminationNotice(SessionTerminationReason.Policy, "first reason");
        core.ApplySessionTerminationNotice(notice);
        core.ApplyHeartbeatReply(new GameHeartbeatReply { Status = GameHeartbeatStatus.StateLost });
        Assert.Same(notice, core.Snapshot.Termination);
        Assert.Null(core.ResumeTicket);
        Assert.Null(core.CreateHello().ResumeTicket);
        Assert.False(core.TryBeginRecovery(true, out _));
        await core.ApplyGameSessionEstablishedAsync(new GameSessionEstablished
        {
            SessionId = "new", ResumeTicket = "new-ticket"
        }, ct);
        Assert.True(core.TryBeginRecovery(true, out _));
        Assert.Equal("new", core.Snapshot.SessionId);
        Assert.Equal("new-ticket", core.CreateHello().ResumeTicket);
        Assert.Equal(0, core.CreateHello().LastReceivedSequence);
    }

    [Theory]
    [InlineData("notice", ClientSessionPhase.Terminated)]
    [InlineData("heartbeat", ClientSessionPhase.Terminated)]
    [InlineData("lost", ClientSessionPhase.StateLost)]
    [InlineData("before-login", ClientSessionPhase.ConnectionFailed)]
    [InlineData("no-ticket", ClientSessionPhase.ConnectionFailed)]
    [InlineData("no-factory", ClientSessionPhase.ConnectionFailed)]
    public async Task Ineligible_disconnect_retires_once_without_a_deadline_or_backoff(
        string scenario, ClientSessionPhase expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var peer = new GameClientTestTransport
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(20),
            HeartbeatTimeout = TimeSpan.FromSeconds(3),
            DisposeRelease = GameClientTestTransport.Signal()
        };
        var scheduler = new ControlledRecoveryScheduler();
        var created = 0;
        var options = scenario == "no-factory"
            ? new LakonaGameClientOptions(peer, new IntegerSerializer())
            : new LakonaGameClientOptions(() => ++created == 1 ? peer : new GameClientTestTransport(),
                new IntegerSerializer());
        options.RecoveryScheduler = scheduler;
        var client = new LakonaGameClientLifecycle(options);
        var ended = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = 0;
        client.Disconnected += error =>
        {
            Interlocked.Increment(ref events);
            ended.TrySetResult(error);
        };

        try
        {
            await client.ConnectAsync(ct);
            if (scenario == "no-ticket")
                await client.StartSessionAsync("local", ct);
            else if (scenario != "before-login")
            {
                peer.EstablishSession();
                await peer.EstablishedAcknowledged.Task.WaitAsync(Guard, ct);
            }

            if (scenario == "notice")
            {
                peer.Push(GameSessionNotificationRpcIds.ServiceId, GameSessionNotificationRpcIds.TerminatedNotificationId,
                    LakonaInternalCodec.EncodeSessionTerminationNotice(
                        new SessionTerminationNotice(SessionTerminationReason.Application, "original notice")));
                Assert.Equal(7, await client.Dispatcher.CallAsync(new RpcMethod<int, int>(42, 1), 7, ct)
                    .AsTask().WaitAsync(Guard, ct));
            }
            if (scenario is "heartbeat" or "lost")
            {
                var status = scenario == "lost" ? GameHeartbeatStatus.StateLost : GameHeartbeatStatus.Terminated;
                peer.HeartbeatReplyStatus = status;
                while (await peer.HeartbeatReplies.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct) != status) { }
                Assert.Equal(status, await peer.HeartbeatReplies.Reader.ReadAsync(ct).AsTask().WaitAsync(Guard, ct));
            }

            var previous = client.Snapshot;
            Assert.Equal(LakonaGameConnectionState.Connected, client.ConnectionState);
            Assert.Equal(0, events);
            peer.Disconnect();
            await Task.WhenAny(ended.Task, scheduler.Waiting.Task).WaitAsync(Guard, ct);
            Assert.Equal(0, scheduler.DelayCount);
            Assert.False(scheduler.DeadlineEntries.Reader.TryRead(out _));
            await ended.Task.WaitAsync(Guard, ct);
            Assert.Equal(expected, client.Snapshot.Phase);
            Assert.Equal(LakonaGameConnectionState.Disconnected, client.ConnectionState);
            Assert.Throws<InvalidOperationException>(client.EnsureApiReady);
            if (expected == ClientSessionPhase.ConnectionFailed)
            {
                Assert.Equal(ClientConnectionFailureKind.Disconnected, client.Snapshot.Failure!.Kind);
                var reason = scenario switch { "no-factory" => "factory", "no-ticket" => "ticket", _ => "session" };
                Assert.Contains(reason, client.Snapshot.Failure.Message, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Equal(expected, previous.Phase);
                Assert.Same(previous.Termination, client.Snapshot.Termination);
            }
            Assert.False(client.DisposeAsync().IsCompleted);
        }
        finally
        {
            peer.DisposeRelease.TrySetResult();
            await client.DisposeAsync().AsTask().WaitAsync(Guard, ct);
        }
        Assert.Equal(1, events);
        Assert.Equal(1, peer.DisposeCount);
        Assert.Equal(scenario == "no-factory" ? 0 : 1, created);
    }
}
