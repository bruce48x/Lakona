using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Abstractions;
using Lakona.Game.Server.Sessions;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class GameHeartbeatTests
{
    [Fact]
    public void Heartbeat_contract_defaults_and_ids_are_stable()
    {
        var request = new GameHeartbeatRequest();
        var reply = new GameHeartbeatReply();

        Assert.Equal(1, request.ProtocolVersion);
        Assert.Null(request.SessionId);
        Assert.Equal(GameHeartbeatStatus.Ok, reply.Status);
        Assert.Null(reply.Message);
        Assert.Equal(GameHandshakeRpcIds.ServiceId, GameHeartbeatRpcIds.ServiceId);
        Assert.Equal(2, GameHeartbeatRpcIds.HeartbeatMethodId);
    }

    [Fact]
    public async Task Heartbeat_service_maps_unbound_connection_to_ok()
    {
        var directory = new InMemoryGameSessionRegistry();
        var service = new GameHeartbeatService(directory);

        var reply = await service.HeartbeatAsync(
            "connection-a",
            new GameHeartbeatRequest(),
            TestContext.Current.CancellationToken);

        Assert.Equal(GameHeartbeatStatus.Ok, reply.Status);
    }

    [Fact]
    public async Task Heartbeat_service_maps_terminated_connection_to_terminated()
    {
        var directory = new InMemoryGameSessionRegistry();
        var session = await directory.StartNewSessionAsync("player-a", TestContext.Current.CancellationToken);
        await directory.BindSessionAsync(session, "connection-a", TestContext.Current.CancellationToken);
        await directory.MarkSessionTerminatedAsync(
            session,
            new SessionTerminationNotice(SessionTerminationReason.Policy, "removed"),
            keepForResume: true,
            TestContext.Current.CancellationToken);
        var service = new GameHeartbeatService(directory);

        var reply = await service.HeartbeatAsync(
            "connection-a",
            new GameHeartbeatRequest(),
            TestContext.Current.CancellationToken);

        Assert.Equal(GameHeartbeatStatus.Terminated, reply.Status);
        Assert.Equal("removed", reply.Message);
    }

    [Fact]
    public async Task Ordinary_heartbeat_never_replays_history_on_an_active_connection()
    {
        var directory = new InMemoryGameSessionRegistry();
        var reliablePush = new RecordingReliablePushRuntime();
        var service = new GameHeartbeatService(directory, reliablePush);
        var session = await directory.StartNewSessionAsync("player-a", TestContext.Current.CancellationToken);
        await directory.BindSessionAsync(session, "connection-a", TestContext.Current.CancellationToken);

        var beforeClientReady = await service.HeartbeatAsync(
            "connection-a",
            new GameHeartbeatRequest(),
            TestContext.Current.CancellationToken);

        var afterClientReady = await service.HeartbeatAsync(
            "connection-a",
            new GameHeartbeatRequest
            {
                SessionId = session.SessionId
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(GameHeartbeatStatus.Ok, beforeClientReady.Status);
        Assert.Equal(GameHeartbeatStatus.Ok, afterClientReady.Status);
        Assert.Empty(reliablePush.Replayed);
    }

    [Fact]
    public async Task Heartbeat_service_reports_state_lost_for_client_session_mismatch()
    {
        var directory = new InMemoryGameSessionRegistry();
        var reliablePush = new RecordingReliablePushRuntime();
        var service = new GameHeartbeatService(directory, reliablePush);
        var session = await directory.StartNewSessionAsync("player-a", TestContext.Current.CancellationToken);
        await directory.BindSessionAsync(session, "connection-a", TestContext.Current.CancellationToken);

        var reply = await service.HeartbeatAsync(
            "connection-a",
            new GameHeartbeatRequest
            {
                SessionId = "stale-session"
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(GameHeartbeatStatus.StateLost, reply.Status);
        Assert.Empty(reliablePush.Replayed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Claimed_heartbeats_follow_the_binding_decision_on_both_connections(bool reliable, bool commit)
    {
        var ct = TestContext.Current.CancellationToken;
        var sessions = new InMemoryGameSessionRegistry();
        var replay = new RecordingReliablePushRuntime();
        var service = new GameHeartbeatService(sessions, reliable ? replay : null);
        var session = await sessions.StartNewSessionAsync("owner", ct);
        await sessions.SetReliablePushPolicyAsync(session, reliable, ct);
        var claim = new GameHeartbeatRequest { SessionId = session.SessionId };
        await sessions.BindSessionAsync(session, "old", ct);
        await sessions.PrepareSessionBindingAsync(session, "new", ct);

        var old = service.HeartbeatAsync("old", claim, ct).AsTask();
        var candidate = service.HeartbeatAsync("new", claim, ct).AsTask();
        Assert.False(old.IsCompleted);
        Assert.False(candidate.IsCompleted);
        Assert.Equal(GameHeartbeatStatus.Ok, (await service.HeartbeatAsync("new", new(), ct)).Status);
        Assert.Equal(GameHeartbeatStatus.StateLost,
            (await service.HeartbeatAsync("old", new() { SessionId = "other" }, ct)).Status);
        Assert.Empty(replay.Replayed);

        if (commit)
            await sessions.CommitSessionBindingAsync(session, "new", ct);
        else
            await sessions.RollbackSessionBindingAsync(session, "new", ct);

        await Task.WhenAll(old, candidate).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(commit ? GameHeartbeatStatus.StateLost : GameHeartbeatStatus.Ok, (await old).Status);
        Assert.Equal(commit ? GameHeartbeatStatus.Ok : GameHeartbeatStatus.StateLost, (await candidate).Status);
        var unbound = commit ? "old" : "new";
        Assert.Equal(GameHeartbeatStatus.StateLost, (await service.HeartbeatAsync(unbound, claim, ct)).Status);
        Assert.Equal(GameHeartbeatStatus.Ok, (await service.HeartbeatAsync(unbound, new(), ct)).Status);
        Assert.Equal(reliable && commit ? 1 : 0, replay.Replayed.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_confirmation_observes_termination_or_removal(bool terminate)
    {
        var ct = TestContext.Current.CancellationToken;
        var sessions = new InMemoryGameSessionRegistry();
        var service = new GameHeartbeatService(sessions);
        var session = await sessions.StartNewSessionAsync("owner", ct);
        await sessions.PrepareSessionBindingAsync(session, "new", ct);
        var claim = new GameHeartbeatRequest { SessionId = session.SessionId };
        var pending = service.HeartbeatAsync("new", claim, ct).AsTask();
        Assert.False(pending.IsCompleted);
        if (terminate)
            await sessions.MarkSessionTerminatedAsync(session,
                new SessionTerminationNotice(SessionTerminationReason.Policy, "removed"), true, ct);
        else
            await sessions.RemoveSessionAsync(session, ct);

        var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(terminate ? GameHeartbeatStatus.Terminated : GameHeartbeatStatus.StateLost, reply.Status);
        if (terminate)
            Assert.Equal("removed", reply.Message);
    }

    [Theory]
    [InlineData("old")]
    [InlineData("new")]
    public async Task Cancelling_a_waiter_leaves_other_waiters_observing_the_actual_disconnect(string connectionId)
    {
        var ct = TestContext.Current.CancellationToken;
        var sessions = new InMemoryGameSessionRegistry();
        var service = new GameHeartbeatService(sessions);
        var session = await sessions.StartNewSessionAsync("owner", ct);
        await sessions.BindSessionAsync(session, "old", ct);
        await sessions.PrepareSessionBindingAsync(session, "new", ct);
        var claim = new GameHeartbeatRequest { SessionId = session.SessionId };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = service.HeartbeatAsync(connectionId, claim, stop.Token).AsTask();
        var pending = service.HeartbeatAsync(connectionId, claim, ct).AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(pending.IsCompleted);
        await sessions.MarkConnectionDisconnectedAsync(connectionId, ct);
        Assert.Equal(GameHeartbeatStatus.StateLost, (await pending.WaitAsync(TimeSpan.FromSeconds(5), ct)).Status);
        await sessions.RollbackSessionBindingAsync(session, "new", ct);
        Assert.Equal(connectionId == "new" ? GameHeartbeatStatus.Ok : GameHeartbeatStatus.StateLost,
            (await service.HeartbeatAsync("old", claim, ct)).Status);
    }

    private sealed class RecordingReliablePushRuntime : IReliablePushRuntime
    {
        public ValueTask<ClientNotificationStatus> PublishGeneratedAsync<TCallback, TPayload>(GameSessionKey session,
            int serviceId, int methodId, string methodName, TPayload payload, CancellationToken cancellationToken = default)
            where TCallback : class => throw new NotSupportedException();
        public List<GameSessionKey> Replayed { get; } = [];

        public ValueTask<ClientNotificationStatus> PublishAsync(
            GameSessionKey session,
            ClientNotificationCommand command,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<ClientNotificationStatus>(ClientNotificationStatus.Failed);
        }

        public ValueTask<bool> TryReplayAsync(
            GameSessionKey session,
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            Replayed.Add(session);
            return new(true);
        }

    }
}
