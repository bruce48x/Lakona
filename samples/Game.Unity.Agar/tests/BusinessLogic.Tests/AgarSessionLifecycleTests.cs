using Server.App.Rooms;
using Server.App.Routing;
using Server.App.Sessions;
using Server.App.Users;
using Lakona.Game.Abstractions;
using Lakona.Game.Server;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Server.App.Generated;
using Server.Hotfix.Matchmaking;
using Server.Hotfix.Players;
using Server.Hotfix.Rooms;
using Server.Hotfix.Sessions;
using Server.Hotfix.Users;
using Shared.Interfaces;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class AgarSessionLifecycleTests
{
    [Fact]
    public async Task RealtimeDisconnectDoesNotRequireControlPlaneServices()
    {
        var services = BuildLifecycleServices(includeActors: true);
        services.RemoveAll<MatchmakingNotifier>();
        await using var provider = services.BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var call = new HotfixLifecycleCall<GameSessionDisconnectedRequest>(
            new GameSessionDisconnectedRequest
            {
                OwnerKey = "player-1",
                SessionId = "realtime-session",
                ConnectionId = "realtime-1"
            });

        await ActivatorUtilities.CreateInstance<RealtimeSessionLifecycle>(provider).SessionDisconnectedAsync(call);
    }

    [Fact]
    public async Task ControlDisconnectMarksUserActorFromRequestOwnerAndConnection()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")), cancellationToken);
        await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionDisconnectedRequest>(
            new GameSessionDisconnectedRequest
            {
                OwnerKey = "player-1",
                SessionId = "control-session",
                ConnectionId = "control-1"
            });

        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionDisconnectedAsync(call);

        var snapshot = await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
            cancellationToken);
        Assert.Equal("", snapshot.ConnectionId);
        Assert.Equal("control-session", snapshot.ControlSessionId);
    }

    [Theory]
    [InlineData("control-session", "control-2")]
    [InlineData("old-session", "")]
    [InlineData("realtime-session", "")]
    public async Task ResumeRestoresOnlyCurrentControlSession(string resumedSessionId, string expectedConnection)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")), cancellationToken);
        await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionDisconnectedRequest>(
            new GameSessionDisconnectedRequest
            {
                OwnerKey = "player-1",
                SessionId = "control-session",
                ConnectionId = "control-1"
            });

        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionDisconnectedAsync(call);

        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionResumedAsync(
            new HotfixLifecycleCall<GameSessionResumedRequest>(new GameSessionResumedRequest
            {
                OwnerKey = "player-1", SessionId = resumedSessionId, ConnectionId = "control-2", BindingVersion = 2
            }));

        var snapshot = await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
            cancellationToken);
        Assert.Equal(expectedConnection, snapshot.ConnectionId);
        Assert.Equal("control-session", snapshot.ControlSessionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_control_callbacks_cannot_overwrite_a_newer_binding_or_revive_a_disconnect(bool reliable)
    {
        var ct = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(ct);
        await using var provider = BuildLifecycleServices(includeActors: true).BuildReadyServiceProvider(ct);
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var lifecycle = ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider);
        var registry = new InMemoryGameSessionRegistry();
        var session = await registry.StartNewSessionAsync("player-1", ct);
        await registry.SetReliablePushPolicyAsync(session, reliable, ct);
        await registry.BindSessionAsync(session, "c0", ct);
        var actorId = ActorIdentity.Create<UserActor, UserId>(new UserId(session.OwnerKey));
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<UserActor>(actorId, ct);
        await LoginAndAttachUserAsync(runtime, session.OwnerKey, "c0", session.SessionId, ct);

        ValueTask<PlayerSessionSnapshot> Snapshot() => runtime.AskAsync<UserActor, PlayerSessionSnapshot>(actorId,
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()), ct);
        async Task<GameSessionSnapshot> ReplaceAsync(string connection)
        {
            await registry.BindSessionAsync(session, connection, ct);
            if (reliable)
                Assert.True(await registry.TryMarkReliableReplayReadyAsync(session, connection, ct));
            var eventData = await registry.TakeResumedSessionAsync(session, connection, ct);
            Assert.NotNull(eventData);
            Assert.Null(await registry.TakeResumedSessionAsync(session, connection, ct));
            return eventData;
        }

        ValueTask Resume(GameSessionSnapshot binding) => lifecycle.SessionResumedAsync(
            new HotfixLifecycleCall<GameSessionResumedRequest>(new GameSessionResumedRequest
            {
                OwnerKey = session.OwnerKey, SessionId = session.SessionId,
                ConnectionId = binding.ConnectionId, BindingVersion = binding.BindingVersion
            }));
        ValueTask Disconnect(GameSessionSnapshot binding) => lifecycle.SessionDisconnectedAsync(
            new HotfixLifecycleCall<GameSessionDisconnectedRequest>(new GameSessionDisconnectedRequest
            {
                OwnerKey = session.OwnerKey, SessionId = session.SessionId,
                ConnectionId = binding.ConnectionId, BindingVersion = binding.BindingVersion
            }));

        // Consume both notifications in order but deliver the earlier one last.
        var older = await ReplaceAsync("c1");
        var current = await ReplaceAsync("c2");
        await Resume(current);
        await Resume(older);
        await Disconnect(older);
        await Resume(new GameSessionSnapshot(session, "unversioned"));
        Assert.Equal("c2", (await Snapshot()).ConnectionId);

        await Disconnect((await registry.MarkConnectionDisconnectedAsync("c2", ct))!);
        await Resume(current);
        Assert.Empty((await Snapshot()).ConnectionId);
        var overtaken = await ReplaceAsync("c3");
        await Disconnect((await registry.MarkConnectionDisconnectedAsync("c3", ct))!);
        await Resume(overtaken);
        Assert.Empty((await Snapshot()).ConnectionId);

        var next = await ReplaceAsync("c4");
        await Resume(next);
        Assert.Equal("c4", (await Snapshot()).ConnectionId);
        await LoginAndAttachUserAsync(runtime, session.OwnerKey, "new", "other-session", ct);
        await Resume(next);
        Assert.Equal("new", (await Snapshot()).ConnectionId);
    }

    [Fact]
    public async Task RealtimeDisconnectPreservesActorOwnedRealtimeStateForResume()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        await hosting.EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")), cancellationToken);
        await hosting.EnsureAsync<RoomActor>(ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")), cancellationToken);

        var login = await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);
        await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.AssignRoomAsync(new PlayerRoomAssignment
            {
                UserId = "player-1",
                SessionToken = login.SessionToken,
                RoomId = "room-1",
                MatchId = "match-1",
                SeatIndex = 0,
                AssignedAtUtc = DateTime.UtcNow
            }),
            cancellationToken);
        await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.AttachRealtimeAsync(new PlayerRealtimeAttachRequest
            {
                UserId = "player-1",
                SessionToken = login.SessionToken,
                RoomId = "room-1",
                MatchId = "match-1",
                RealtimeSessionId = "realtime-session"
            }),
            cancellationToken);
        await TestHotfix.CreateRoomAsync(
            provider,
            actors,
            "room-1",
            new RoomCreateRequest
            {
                RoomId = "room-1",
                MatchId = "match-1",
                CreatedByUserId = "player-1",
                CreatedAtUtc = DateTime.UtcNow,
                Players =
                [
                    new PlayerRoomAssignment
                    {
                        UserId = "player-1",
                        SessionToken = login.SessionToken,
                        ConnectionId = "control-1",
                        RoomId = "room-1",
                        MatchId = "match-1",
                        SeatIndex = 0,
                        AssignedAtUtc = DateTime.UtcNow
                    }
                ]
            },
            cancellationToken);
        await actors.AskAsync<RoomActor, RoomSettlementResult>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")),
            (actor, _) => actor.SetReadyAsync(new RoomPlayerReadyRequest
            {
                UserId = "player-1",
                RoomId = "room-1",
                IsReady = true,
                RealtimeSessionId = "realtime-session",
                UpdatedAtUtc = DateTime.UtcNow
            }),
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionDisconnectedRequest>(
            new GameSessionDisconnectedRequest
            {
                OwnerKey = "player-1",
                SessionId = "realtime-session",
                ConnectionId = "realtime-1"
            });

        await ActivatorUtilities.CreateInstance<RealtimeSessionLifecycle>(provider).SessionDisconnectedAsync(call);

        var user = await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
            cancellationToken);
        var room = await actors.AskAsync<RoomActor, RoomSnapshot>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")),
            (actor, _) => actor.GetSnapshotAsync(new RoomSnapshotRequest()),
            cancellationToken);
        var roomPlayer = Assert.Single(room.Players);
        Assert.Equal("realtime-session", user.RealtimeSessionId);
        Assert.Equal("realtime-session", roomPlayer.RealtimeSessionId);
        Assert.True(roomPlayer.IsReady);
        Assert.True(roomPlayer.IsConnected);
    }

    [Fact]
    public async Task RealtimeExpiryClearsOnlyRealtimeState()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        await TestHotfix.LoadCurrentAsync(provider, cancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        await hosting.EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")), cancellationToken);
        await hosting.EnsureAsync<RoomActor>(ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")), cancellationToken);

        var login = await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);
        await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.AssignRoomAsync(new PlayerRoomAssignment
            {
                UserId = "player-1",
                SessionToken = login.SessionToken,
                RoomId = "room-1",
                MatchId = "match-1",
                SeatIndex = 0,
                AssignedAtUtc = DateTime.UtcNow
            }),
            cancellationToken);
        await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.AttachRealtimeAsync(new PlayerRealtimeAttachRequest
            {
                UserId = "player-1",
                SessionToken = login.SessionToken,
                RoomId = "room-1",
                MatchId = "match-1",
                RealtimeSessionId = "realtime-session"
            }),
            cancellationToken);
        await TestHotfix.CreateRoomAsync(
            provider,
            actors,
            "room-1",
            new RoomCreateRequest
            {
                RoomId = "room-1",
                MatchId = "match-1",
                CreatedByUserId = "player-1",
                CreatedAtUtc = DateTime.UtcNow,
                Players =
                [
                    new PlayerRoomAssignment
                    {
                        UserId = "player-1",
                        SessionToken = login.SessionToken,
                        ConnectionId = "control-1",
                        RoomId = "room-1",
                        MatchId = "match-1",
                        SeatIndex = 0,
                        AssignedAtUtc = DateTime.UtcNow
                    }
                ]
            },
            cancellationToken);
        await actors.AskAsync<RoomActor, RoomSettlementResult>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")),
            (actor, _) => actor.SetReadyAsync(new RoomPlayerReadyRequest
            {
                UserId = "player-1",
                RoomId = "room-1",
                IsReady = true,
                RealtimeSessionId = "realtime-session",
                UpdatedAtUtc = DateTime.UtcNow
            }),
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionExpiredRequest>(
            new GameSessionExpiredRequest
            {
                OwnerKey = "player-1",
                SessionId = "realtime-session",
                ConnectionId = "realtime-1"
            });

        await ActivatorUtilities.CreateInstance<RealtimeSessionLifecycle>(provider).SessionExpiredAsync(call);

        var user = await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
            cancellationToken);
        var room = await actors.AskAsync<RoomActor, RoomSnapshot>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId("room-1")),
            (actor, _) => actor.GetSnapshotAsync(new RoomSnapshotRequest()),
            cancellationToken);
        var roomPlayer = Assert.Single(room.Players);
        Assert.Equal("", user.RealtimeSessionId);
        Assert.Equal("control-session", user.ControlSessionId);
        Assert.Equal("", roomPlayer.RealtimeSessionId);
        Assert.False(roomPlayer.IsReady);
        Assert.False(roomPlayer.IsConnected);
    }

    [Fact]
    public async Task StaleControlRequestsCannotChangeCurrentMatchmakingOrRoom()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = BuildLifecycleServices(includeActors: true).BuildReadyServiceProvider(ct);
        await TestHotfix.LoadCurrentAsync(provider, ct);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var id = new UserId("player-1");
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(id), ct);
        var oldLogin = await LoginAndAttachUserAsync(actors, "player-1", "connection", "old", ct);
        var login = await LoginAndAttachUserAsync(actors, "player-1", "connection", "new", ct);
        var user = provider.GetRequiredService<ActorAccess>().Route<UserActor>(id);
        var queued = await user.CallAsync(static behavior => behavior.MarkQueuedAsync,
            new PlayerSessionQueueRequest { UserId = "player-1", ControlSessionId = "new", TicketId = "new-ticket" }, ct);
        Assert.True(queued.Queued);

        var player = ActivatorUtilities.CreateInstance<PlayerService>(provider);
        var stale = new GameSessionKey("player-1", "old");
        await player.StartMatchmakingAsync(new PlayerServiceCall<MatchmakingRequest>(
            new MatchmakingRequest(), "connection", stale, GameSessionItems.Empty, provider, actors, new TestGameServer()));
        await player.CancelMatchmakingAsync(new PlayerServiceCall<CancelMatchmakingRequest>(
            new CancelMatchmakingRequest(), "connection", stale, GameSessionItems.Empty, provider, actors, new TestGameServer()));
        var staleQueue = await user.CallAsync(static behavior => behavior.MarkQueuedAsync,
            new PlayerSessionQueueRequest { UserId = "player-1", ControlSessionId = "old", TicketId = "old-ticket" }, ct);
        Assert.False(staleQueue.Queued);
        await user.CallAsync(static behavior => behavior.ClearQueueAsync,
            new PlayerSessionQueueClearRequest { UserId = "player-1", TicketId = "old-ticket" }, ct);
        await user.CallAsync(static behavior => behavior.AssignRoomAsync, new PlayerRoomAssignment
        {
            UserId = "player-1", SessionToken = oldLogin.SessionToken, ControlSessionId = "old", RoomId = "old-room"
        }, ct);
        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionDisconnectedAsync(
            new HotfixLifecycleCall<GameSessionDisconnectedRequest>(new GameSessionDisconnectedRequest
            {
                OwnerKey = "player-1", SessionId = "old", ConnectionId = "connection"
            }));

        var current = await user.CallAsync(static behavior => behavior.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), ct);
        Assert.Equal(login.SessionToken, current.SessionToken);
        Assert.Equal("connection", current.ConnectionId);
        Assert.Equal("new-ticket", current.MatchmakingTicketId);
        Assert.Empty(current.CurrentRoomId);
    }

    [Fact]
    public async Task StaleControlSessionExpiryDoesNotReleaseNewerUserSession()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")), cancellationToken);
        await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-new",
            "control-session-new",
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionExpiredRequest>(
            new GameSessionExpiredRequest
            {
                OwnerKey = "player-1",
                SessionId = "control-session-old",
                ConnectionId = "control-old"
            });

        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionExpiredAsync(call);

        var snapshot = await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
            ActorIdentity.Create<UserActor, UserId>(new UserId("player-1")),
            (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
            cancellationToken);
        Assert.Equal("control-new", snapshot.ConnectionId);
        Assert.Equal("control-session-new", snapshot.ControlSessionId);
    }

    [Fact]
    public async Task ControlSessionExpiryReleasesUserActor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var identity = ActorIdentity.Create<UserActor, UserId>(new UserId("player-1"));
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<UserActor>(identity, cancellationToken);
        await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);

        var call = new HotfixLifecycleCall<GameSessionExpiredRequest>(
            new GameSessionExpiredRequest
            {
                OwnerKey = "player-1",
                SessionId = "control-session",
                ConnectionId = "control-1"
            });

        await ActivatorUtilities.CreateInstance<ControlSessionLifecycle>(provider).SessionExpiredAsync(call);

        await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
            await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
                identity,
                (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
                cancellationToken));
    }

    [Fact]
    public async Task LogoutReleaseDestroysUserActorAndNextLoginRestoresProfile()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await TestHotfix.LoadCurrentAsync(cancellationToken);
        await using var provider = BuildLifecycleServices(includeActors: true)
            .BuildReadyServiceProvider(TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var identity = ActorIdentity.Create<UserActor, UserId>(new UserId("player-1"));
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<UserActor>(identity, cancellationToken);
        var firstLogin = await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-1",
            "control-session",
            cancellationToken);
        Assert.Equal(1, firstLogin.LoginCount);

        var player = ActivatorUtilities.CreateInstance<PlayerService>(provider);
        await player.LogoutAsync(new PlayerServiceCall<LogoutRequest>(
            new LogoutRequest(), "control-1", new GameSessionKey("player-1", "control-session"),
            GameSessionItems.Empty, provider, actors, new TestGameServer()));

        await actors.WaitForDeactivationAsync(identity, cancellationToken);
        await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
            await actors.AskAsync<UserActor, PlayerSessionSnapshot>(
                identity,
                (actor, _) => actor.GetSnapshotAsync(new PlayerSessionSnapshotRequest()),
                cancellationToken));

        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<UserActor>(identity, cancellationToken);
        var secondLogin = await LoginAndAttachUserAsync(
            actors,
            "player-1",
            "control-2",
            "control-session-2",
            cancellationToken);
        Assert.Equal(2, secondLogin.LoginCount);
        Assert.NotEqual("", secondLogin.SessionToken);
    }

    private static ValueTask<UserLoginResult> LoginAndAttachUserAsync(
        IActorRuntime actors,
        string userId,
        string connectionId,
        string controlSessionId,
        CancellationToken cancellationToken)
    {
        return actors.AskAsync<UserActor, UserLoginResult>(
            ActorIdentity.Create<UserActor, UserId>(new UserId(userId)),
            (actor, _) => actor.LoginAndAttachAsync(new UserLoginAndAttachRequest
            {
                Password = "pw",
                ConnectionId = connectionId,
                ControlSessionId = controlSessionId
            }),
            cancellationToken);
    }

    private static ServiceCollection BuildLifecycleServices(bool includeActors)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestClusterRpc();
        services.AddLakonaGameServer();
        services.AddSingleton<MatchmakingNotifier>();
        if (includeActors)
        {
            services.AddGeneratedActorSelectorTestDependencies();
        }

        return services;
    }

    private sealed class ThrowingActorRuntime : IActorRuntime
    {
        public ValueTask TellAsync<TActor>(
            ActorId id,
            Func<TActor, CancellationToken, ValueTask> message,
            CancellationToken cancellationToken = default)
            where TActor : class, IActor
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public ActorTellResult TryTell<TActor>(
            ActorId id,
            Func<TActor, CancellationToken, ValueTask> message,
            CancellationToken cancellationToken = default)
            where TActor : class, IActor
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public ValueTask TellAsync(
            Type actorType,
            ActorId id,
            Func<IActor, CancellationToken, ValueTask> message,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public ActorTellResult TryTell(
            Type actorType,
            ActorId id,
            Func<IActor, CancellationToken, ValueTask> message,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public ValueTask<TResult> AskAsync<TActor, TResult>(
            ActorId id,
            Func<TActor, CancellationToken, ValueTask<TResult>> message,
            CancellationToken cancellationToken = default)
            where TActor : class, IActor
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public bool TryGetMailboxMetrics(ActorId id, out ActorMailboxMetrics metrics)
        {
            metrics = default;
            return false;
        }

        public IReadOnlyList<ActorId> GetActiveActorIds(Type actorType)
        {
            throw new InvalidOperationException("Actor runtime should not be used by this test path.");
        }

        public ActorState GetState(ActorId id)
        {
            return ActorState.Dead;
        }

    }

    private sealed class TestGameServer : ILakonaGameServer
    {
        public ValueTask<GameSessionKey> StartSessionAsync<TLifecycle>(string ownerKey, CancellationToken cancellationToken = default)
            where TLifecycle : class, Lakona.Game.Server.Hotfix.IGameSessionLifecycle => StartSessionAsync(ownerKey, cancellationToken);
        public ValueTask<GameSessionKey> StartSessionAsync<TLifecycle>(string ownerKey, string connectionId, CancellationToken cancellationToken = default)
            where TLifecycle : class, Lakona.Game.Server.Hotfix.IGameSessionLifecycle => StartSessionAsync(ownerKey, connectionId, cancellationToken);

        public ValueTask<GameSessionKey> StartSessionAsync(
            string ownerKey,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameSessionKey>(new GameSessionKey(ownerKey, "session"));
        }

        public ValueTask<GameSessionKey> StartSessionAsync(
            string ownerKey,
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameSessionKey>(new GameSessionKey(ownerKey, "session"));
        }

        public ValueTask BindSessionAsync(
            GameSessionKey session,
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask MarkSessionDisconnectedAsync(
            GameSessionKey session,
            string? connectionId = null,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask SetSessionItemAsync(
            GameSessionKey session,
            string key,
            GameSessionItemValue value,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask<GameSessionItemValue?> GetSessionItemAsync(
            GameSessionKey session,
            string key,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameSessionItemValue?>((GameSessionItemValue?)null);
        }

        public ValueTask<GameSessionItems> GetSessionItemsAsync(
            GameSessionKey session,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameSessionItems>(GameSessionItems.Empty);
        }

        public ValueTask RemoveSessionItemAsync(
            GameSessionKey session,
            string key,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

        public ValueTask TerminateSessionAsync(
            GameSessionKey session,
            SessionTerminationReason reason,
            string? message = null,
            SessionTerminationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return default;
        }

    }
}
