using System.Reflection;
using Dapper;
using Npgsql;
using Server.App.Infrastructure.Redis;
using Server.App.Routing;
using Server.App.Leaderboard;
using Server.App.Matchmaking;
using Server.App.Rooms;
using Server.App.Sessions;
using Server.App.Users;
using Lakona.Game.Abstractions;
using Lakona.Game.Cluster;
using Lakona.Rpc.Server;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Configuration;
using Shared.Gameplay;
using Lakona.Game.Server;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Server.App.Generated;
using Server.Hotfix.Leaderboard;
using Server.Hotfix.Matchmaking;
using Server.Hotfix.Players;
using Server.Hotfix.Rooms;
using Server.Hotfix.Users;
using Shared.Interfaces;
using System.Text.Json;
using Xunit;

namespace Agar.Unity.Tests;

public sealed class AgarHotfixTests
{
    [Fact]
    public async Task StartingMatchmakingLifecycleWithoutHotfixScopeFailsFast()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        services.AddGeneratedActorSelectorTestDependencies();

        await using var provider = services.BuildReadyServiceProvider(cancellationToken);
        var actorId = ActorId.From("missing-timer-scope");
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<MatchmakingActor>(actorId, cancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<IActorRuntime>()
                .TellAsync<MatchmakingActor>(
                    actorId,
                    (actor, _) => actor.StartMatchmakingLifecycleAsync(cancellationToken),
                    cancellationToken)
                .AsTask());

        Assert.Equal(
            "Lakona timers can only be used inside an active hotfix execution scope.",
            exception.Message);
    }

    [Fact]
    public void AgarHotfixTimers_DoNotRegisterRemovedMessageHandlers()
    {
        var root = TestHotfix.FindRepositoryRoot();
        var hotfixFiles = Directory.GetFiles(
            Path.Combine(root, "samples", "Game.Unity.Agar", "Server", "Hotfix"),
            "*.cs",
            SearchOption.AllDirectories);

        foreach (var file in hotfixFiles)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain(string.Concat("I", "Fea", "ture", "MessageHandler"), text, StringComparison.Ordinal);
            Assert.DoesNotContain(string.Concat("Fea", "ture", "MessageReply"), text, StringComparison.Ordinal);
            Assert.DoesNotContain(string.Concat("Fea", "ture", "MessageRequest"), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Hotfix_reload_succeeds_without_cluster_remote_actor_services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        await using var rootServices = services.BuildReadyServiceProvider(
            TestContext.Current.CancellationToken);
        await using var manager = TestHotfix.CreateManager(rootServices);

        var reload = await manager.ReloadAsync(TestContext.Current.CancellationToken);

        Assert.True(reload.Succeeded, TestHotfix.BuildReloadDiagnostics(reload));

        using var lease = ((IHotfixRuntimeAccessor)manager).AcquireCurrent();
        var map = lease.Services.GetRequiredService<RpcServiceExceptionHandler>();
        var failure = new RpcServiceExceptionContext(new InvalidOperationException(), "Login", "LoginAsync", 1, typeof(LoginReply));
        Assert.Equal(1000, Assert.IsType<LoginReply>(map(failure)).Code);
        Assert.Equal(1000, Assert.IsType<RealtimeAttachReply>(map(failure with { ResponseType = typeof(RealtimeAttachReply) })).Code);
        Assert.Equal(1000, Assert.IsType<LeaderboardReply>(map(failure with { ResponseType = typeof(LeaderboardReply) })).Code);
        Assert.Null(map(failure with { ResponseType = typeof(string) }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GuestCanLogBackInByAccountAndOldLogoutCannotReleaseNewSession(bool releaseAlreadyStarted)
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        services.RemoveAll<NodeRoleCatalog>();
        services.AddSingleton(new NodeRoleCatalog(["data"], [typeof(UserActor)]));
        services.AddSingleton(new ActorHostDescriptorCatalog(
        [
            new ActorHostDescriptor(
                "user",
                "placement:Server.App.Users.UserActor",
                "test")
        ]));
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "gateway-1", Roles = ["data"] },
            Endpoints =
            [
                new LakonaGameEndpointOptions
                {
                    Transport = "websocket",
                    Serializer = "memorypack",
                    Host = "127.0.0.1",
                    Port = 20000,
                    Path = "/ws",
                    RpcServices = ["login", "player"]
                }
            ]
        });
        var matchmakingNotifierType = typeof(LoginService).Assembly.GetType("Server.Hotfix.Matchmaking.MatchmakingNotifier", throwOnError: true)!;
        services.AddSingleton(matchmakingNotifierType);

        await using var provider = services.BuildReadyServiceProvider(cancellationToken);
        await TestHotfix.LoadCurrentRuntimeAsync(provider, cancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var service = new LoginService(
            provider.GetRequiredService<ActorAccess>(),
            provider.GetRequiredService<ILogger<LoginService>>());
        var gameServer = new TestGameServer();
        var call = new LoginServiceCall<LoginRequest>(
            new LoginRequest { GuestLogin = true },
            "control-connection-1",
            currentSession: null,
            GameSessionItems.Empty,
            provider,
            actors,
            gameServer);

        var reply = await service.LoginAsync(call);

        Assert.Equal(LoginResultCodes.Ok, reply.Code);
        Assert.StartsWith("guest-", reply.Account, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(reply.Password));
        Assert.Equal(reply.Account, reply.PlayerId);

        var user = provider.GetRequiredService<ActorAccess>().Route<UserActor>(new UserId(reply.PlayerId));
        var first = await user.CallAsync(static behavior => behavior.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), cancellationToken);
        var release = new ControlSessionRequest { SessionId = first.ControlSessionId, ConnectionId = first.ConnectionId };
        if (releaseAlreadyStarted)
        {
            var releasing = await user.CallAsync(static behavior => behavior.BeginControlReleaseAsync, release, cancellationToken);
            Assert.Equal(reply.Token, releasing.SessionToken);
        }

        // A new session can also be bound on the same physical connection.
        var connection = releaseAlreadyStarted ? "control-connection-2" : first.ConnectionId;
        var next = await service.LoginAsync(new LoginServiceCall<LoginRequest>(
            new LoginRequest { Account = reply.Account, Password = reply.Password },
            connection, null, GameSessionItems.Empty, provider, actors, gameServer));
        Assert.Equal(LoginResultCodes.Ok, next.Code);
        Assert.Equal(reply.PlayerId, next.PlayerId);
        Assert.NotEqual(reply.Token, next.Token);

        var player = ActivatorUtilities.CreateInstance<PlayerService>(provider);
        if (releaseAlreadyStarted)
            await user.CallAsync(static behavior => behavior.CompleteControlReleaseAsync, release, cancellationToken);
        else
            await player.LogoutAsync(new PlayerServiceCall<LogoutRequest>(
                new LogoutRequest(), first.ConnectionId, new GameSessionKey(reply.PlayerId, first.ControlSessionId),
                GameSessionItems.Empty, provider, actors, gameServer));

        var current = await user.CallAsync(static behavior => behavior.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), cancellationToken);
        Assert.Equal(next.Token, current.SessionToken);
        Assert.NotEqual(first.ControlSessionId, current.ControlSessionId);
        Assert.Equal(connection, current.ConnectionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccountReloginReturnsOnlyTheReplacedRoomSeat(bool missImmediateCleanup)
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        services.AddGeneratedActorSelectorTestDependencies();
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "gateway-1", Roles = ["data", "battle"] }
        });
        await using var provider = services.BuildReadyServiceProvider(ct);
        await TestHotfix.LoadCurrentRuntimeAsync(provider, ct);
        var access = provider.GetRequiredService<ActorAccess>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var login = ActivatorUtilities.CreateInstance<LoginService>(provider);
        var server = new TestGameServer();
        ValueTask<LoginReply> Login(string password, string connection) => login.LoginAsync(new LoginServiceCall<LoginRequest>(
            new LoginRequest { Account = "player", Password = password }, connection, null, GameSessionItems.Empty,
            provider, runtime, server));
        var first = await Login("password", "first");
        var user = access.Route<UserActor>(new UserId("player"));
        var original = await user.CallAsync(static b => b.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), ct);
        const string roomId = "old-room";
        var assignment = new PlayerRoomAssignment
        {
            UserId = "player", RoomId = roomId, MatchId = "match", SessionToken = first.Token,
            ControlSessionId = original.ControlSessionId
        };
        var roomKey = new RoomId(roomId);
        var roomIdentity = ActorIdentity.Create<RoomActor, RoomId>(roomKey);
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<RoomActor>(roomIdentity, ct);
        await TestHotfix.CreateRoomAsync(provider, runtime, roomId, new RoomCreateRequest
        {
            RoomId = roomId, MatchId = "match", Players = [assignment,
                new PlayerRoomAssignment { UserId = "peer", ControlSessionId = "peer-session", SeatIndex = 1 }]
        }, ct);
        assignment.TicketId = "first-ticket";
        await user.CallAsync(static b => b.MarkQueuedAsync, new PlayerSessionQueueRequest
        {
            UserId = assignment.UserId, ControlSessionId = assignment.ControlSessionId, TicketId = assignment.TicketId
        }, ct);
        await user.CallAsync(static b => b.AssignRoomAsync, assignment, ct);
        var room = access.Route<RoomActor>(roomKey);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Login("wrong", "second"));
        Assert.Equal(roomId, (await user.CallAsync(static b => b.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), ct)).CurrentRoomId);
        Assert.Equal(2, (await room.CallAsync(static b => b.GetSnapshotAsync, new RoomSnapshotRequest(), ct)).ConnectedCount);

        string nextToken;
        if (missImmediateCleanup)
        {
            // The player actor committed the login, but the gateway never dispatched cleanup.
            var replacement = await user.CallAsync(static b => b.LoginAndAttachAsync,
                new UserLoginAndAttachRequest { Password = "password", ConnectionId = "third", ControlSessionId = "new" }, ct);
            Assert.True(replacement.HasPendingRoomLeaves);
            nextToken = replacement.SessionToken;
            var scheduler = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
                .Single(service => service.GetType().Name == "LakonaTimerScheduler");
            await scheduler.StartAsync(ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            while ((await room.CallAsync(static b => b.GetSnapshotAsync, new RoomSnapshotRequest(), deadline.Token)).ConnectedCount == 2)
                await Task.Delay(100, deadline.Token);
        }
        else
        {
            nextToken = (await Login("password", "third")).Token;
        }
        var remaining = await room.CallAsync(static b => b.GetSnapshotAsync, new RoomSnapshotRequest(), ct);
        Assert.True(Assert.Single(remaining.Players, p => p.UserId == "peer").IsConnected);
        Assert.False(Assert.Single(remaining.Players, p => p.UserId == "player").IsConnected);
        await room.CallAsync(static b => b.LeaveAsync, new RoomPlayerLeaveRequest
        {
            UserId = "peer", RoomId = roomId, ControlSessionId = "peer-session"
        }, ct);
        await runtime.WaitForDeactivationAsync(roomIdentity, ct);
        var current = await user.CallAsync(static b => b.GetSnapshotAsync, new PlayerSessionSnapshotRequest(), ct);
        Assert.Equal(nextToken, current.SessionToken);
        Assert.Empty(current.CurrentRoomId);
        var queueId = ActorId.From("default");
        await provider.GetRequiredService<ActorActivationCatalog>().EnsureAsync<MatchmakingActor>(queueId, ct);
        var queued = await runtime.AskAsync<MatchmakingActor, MatchmakingEnqueueResult>(queueId,
            (actor, _) => actor.EnqueueAsync(new MatchmakingEnqueueRequest
            {
                UserId = "player", ControlSessionId = current.ControlSessionId, SessionToken = nextToken
            }), ct);
        Assert.True(queued.Queued);
    }

    [Fact]
    public async Task Leaderboard_query_uses_existing_global_leaderboard_actor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "gateway-1", Roles = ["gateway"] },
            Endpoints =
            [
                new LakonaGameEndpointOptions
                {
                    Transport = "websocket",
                    Serializer = "memorypack",
                    Host = "127.0.0.1",
                    Port = 20000,
                    Path = "/ws",
                    RpcServices = ["login", "player"]
                }
            ]
        });
        services.RemoveAll<IClusterMembership>();
        services.AddSingleton<IClusterMembership>(new FixedMembership(CreateDataMembership()));
        services.RemoveAll<IRemoteActorInvoker>();
        services.AddSingleton<IRemoteActorInvoker>(provider => new StateStoreRemoteActorInvoker(
            provider.GetRequiredService<IActorDirectory>()));
        var matchmakingNotifierType = typeof(LoginService).Assembly.GetType("Server.Hotfix.Matchmaking.MatchmakingNotifier", throwOnError: true)!;
        services.AddSingleton(matchmakingNotifierType);

        await using var provider = services.BuildReadyServiceProvider(
            TestContext.Current.CancellationToken);
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<LeaderboardActor>(ActorId.From("leaderboard/@startup/gateway-1"), TestContext.Current.CancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var hotfixRuntime = await TestHotfix.LoadCurrentRuntimeAsync(provider, TestContext.Current.CancellationToken);
        var gameServer = new TestGameServer();
        var call = new PlayerServiceCall<LeaderboardRequest>(
            new LeaderboardRequest { TopN = 5 },
            "control-connection-1",
            new GameSessionKey("player-1", "session-1"),
            GameSessionItems.Empty,
            hotfixRuntime.HotfixServices,
            actors,
            gameServer);

        var reply = await hotfixRuntime.Invoker
            .InvokeAsync<IPlayerService, PlayerServiceCall<LeaderboardRequest>, LeaderboardReply>(
                4,
                call,
                TestContext.Current.CancellationToken);

        Assert.Equal(0, reply.Code);
        Assert.Equal(ActorState.Active, actors.GetState(ActorId.From("leaderboard/@startup/gateway-1")));
    }

    [Fact]
    public async Task Battle_submit_input_routes_when_session_items_are_valid()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var context = await CreateBattleInputContextAsync("battle-service-input-valid", cancellationToken);
        await SetBattleSessionItemsAsync(
            context.GameServer,
            context.Session,
            context.RoomId,
            "realtime-session-1",
            cancellationToken);

        var after = await InvokeBattleInputAndReadAsync(
            context,
            moveX: 0.5f,
            moveY: -0.75f,
            lastReceivedServerTick: 0,
            cancellationToken);

        Assert.Equal(0.5f, after.InputX);
        Assert.Equal(-0.75f, after.InputY);
        Assert.Equal(0, after.LastReceivedServerTick);
    }

    [Theory]
    [InlineData(BattleSessionItemsCase.Missing)]
    [InlineData(BattleSessionItemsCase.BlankRoomId)]
    [InlineData(BattleSessionItemsCase.BlankRealtimeSessionId)]
    [InlineData(BattleSessionItemsCase.WrongKindRoomId)]
    public async Task Battle_submit_input_rejects_invalid_session_items(BattleSessionItemsCase sessionItemsCase)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var context = await CreateBattleInputContextAsync($"battle-service-input-reject-{sessionItemsCase}", cancellationToken);
        await SetBattleSessionItemsAsync(context.GameServer, context.Session, sessionItemsCase, context.RoomId, cancellationToken);
        var before = await ReadRoomSubmittedInputAsync(context.Actors, context.RoomId, cancellationToken);

        var after = await InvokeBattleInputAndReadAsync(
            context,
            moveX: 1f,
            moveY: 0.5f,
            lastReceivedServerTick: 88,
            cancellationToken);

        Assert.Equal(before, after);
    }

    [Fact]
    public void Hotfix_startup_registers_current_leaderboard_actor()
    {
        var actors = new ActorHostBuilder();

        Server.Hotfix.HotfixStartup.ConfigureActors(actors);

        var declaration = Assert.Single(actors.Startups, startup => startup.ActorType == typeof(LeaderboardActor));
        Assert.Equal(typeof(LeaderboardId), declaration.KeyType);
    }

    [Fact]
    public void Hotfix_behavior_sources_do_not_use_system_class_names()
    {
        var root = Path.Combine(TestHotfix.FindRepositoryRoot(), "samples", "Game.Unity.Agar");
        var hotfixRoots = new[]
        {
            Path.Combine(root, "Server", "Hotfix")
        };

        foreach (var file in hotfixRoots.SelectMany(static path => Directory.GetFiles(path, "*.cs", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("System.cs", file, StringComparison.Ordinal);
            Assert.DoesNotMatch("""\bclass\s+\w*System\b""", text);
        }
    }

    [Fact]
    public void Hotfix_modules_use_constructor_injection_instead_of_service_location()
    {
        var root = Path.Combine(TestHotfix.FindRepositoryRoot(), "samples", "Game.Unity.Agar", "Server", "Hotfix");
        var hotfixFiles = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));

        foreach (var file in hotfixFiles)
        {
            var text = File.ReadAllText(file);

            Assert.DoesNotContain(".GetService<", text, StringComparison.Ordinal);
            Assert.DoesNotContain(".GetRequiredService<", text, StringComparison.Ordinal);
            Assert.DoesNotContain("GetCurrentHotfixServices", text, StringComparison.Ordinal);
            Assert.DoesNotContain("call.Services", text, StringComparison.Ordinal);
            Assert.DoesNotContain("tick.Services", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(99, null)]
    [InlineData(1, null)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public async Task Successful_room_settlement_removes_the_room_actor(int rank, int? retryOffset)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        const string roomId = "settled-room";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "gateway-1" }
        });

        services.RemoveAll<IClusterMembership>();
        services.AddSingleton<IClusterMembership>(new FixedMembership(CreateDataMembership()));
        await using var provider = services.BuildReadyServiceProvider(cancellationToken);
        var hotfix = await TestHotfix.LoadCurrentRuntimeAsync(provider, cancellationToken);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var userId = new UserId("player-1");
        var roomActorId = ActorIdentity.Create<RoomActor, RoomId>(new RoomId(roomId));
        await hosting.EnsureAsync<MatchmakingActor>(ActorId.From("matchmaking/@startup/gateway-1"), cancellationToken);
        await hosting.EnsureAsync<LeaderboardActor>(ActorId.From("leaderboard/@startup/gateway-1"), cancellationToken);
        var store = provider.GetRequiredService<PostgresUserStore>();
        await TestPersistence.InsertUserAsync(provider, new PersistedUser
        {
            UserId = "player-1", PasswordHash = "hash", CreatedAtUtc = DateTime.UtcNow, LastLoginAtUtc = DateTime.UtcNow
        }, cancellationToken);
        await hosting.EnsureAsync<UserActor>(ActorIdentity.Create<UserActor, UserId>(userId), cancellationToken);
        await CreateReadyStartedRoomAsync(provider, roomId, cancellationToken);
        await runtime.AskAsync<RoomActor, bool>(
            roomActorId,
            static (actor, _) =>
            {
                GetRoomState(actor).LastPublishedFrame = FrameSyncProtocol.RoundFrameCount + 1;
                return ValueTask.FromResult(true);
            },
            cancellationToken);

        async Task<RoomSettlementResult> ReportAsync(int offset, int place, string reportedPlayer = "player-1") =>
            await provider.GetRequiredService<ActorAccess>()
                .Local<RoomActor>(new RoomId(roomId))
                .CallAsync(
                    static behavior => behavior.SubmitMatchResultAsync,
                    new RoomMatchResultSubmitRequest
                    {
                        UserId = "player-1",
                        RealtimeSessionId = "realtime-session-1",
                        SubmittedAtUtc = DateTime.UtcNow,
                        Result = new FrameSyncMatchResult
                        {
                            RoomId = roomId,
                            MatchId = "match-1",
                            Frame = FrameSyncProtocol.RoundFrameCount + offset,
                            Players =
                            [
                                new FrameSyncPlayerResult
                                {
                                    PlayerId = reportedPlayer,
                                    Rank = place,
                                    Mass = 10,
                                    IsWinner = place == 1
                                }
                            ]
                        }
                    },
                    cancellationToken);

        Assert.False((await ReportAsync(2, rank)).Succeeded);
        Assert.False((await ReportAsync(0, rank, "different-player")).Succeeded);
        Assert.False((await ReportAsync(0, rank, "AI01")).Succeeded);
        var redis = provider.GetRequiredService<RedisLeaderboardState>();
        var database = redis.Connection!.GetDatabase();
        var key = $"{redis.KeyPrefix}:leaderboard:weekly:{store.PeriodAt(store.UtcNow)}:scores";
        if (retryOffset.HasValue)
        {
            await database.ListRightPushAsync(key, "unavailable");
            var failure = await Record.ExceptionAsync(() => ReportAsync(0, rank));
            Assert.NotNull(failure);
            Assert.Contains("WRONGTYPE", failure.ToString(), StringComparison.Ordinal);
            Assert.Equal(1, (await store.LoadAsync("player-1", cancellationToken))!.WinCount);
            Assert.True(await database.KeyDeleteAsync(key));
            var conflict = await ReportAsync(1, 2);
            Assert.False(conflict.Succeeded);
            Assert.Contains("conflict", conflict.Message, StringComparison.Ordinal);
        }

        if (retryOffset is { } retry)
        {
            var receipt = await ReportAsync(retry, rank);
            Assert.True(receipt.Succeeded, receipt.Message);
            Assert.True(receipt.AlreadyApplied);
        }
        else
        {
            var server = provider.GetRequiredService<ILakonaGameServer>();
            var session = await server.StartSessionAsync("player-1", "battle-connection-1", cancellationToken);
            var report = new FrameSyncMatchResult
            {
                RoomId = roomId, MatchId = "match-1", Frame = FrameSyncProtocol.RoundFrameCount,
                Players = [new FrameSyncPlayerResult { PlayerId = "player-1", Rank = rank, IsWinner = rank == 1 }]
            };
            async Task<BattleServiceCall<FrameSyncMatchResult>> CreateCallAsync() =>
                new(report, "battle-connection-1", session, await server.GetSessionItemsAsync(session, cancellationToken),
                    hotfix.HotfixServices, runtime, server);
            async Task<MatchReportReply> SendAsync() => await hotfix.Invoker
                .InvokeAsync<IBattleService, BattleServiceCall<FrameSyncMatchResult>, MatchReportReply>(
                    4, await CreateCallAsync(), cancellationToken);

            Assert.Equal(MatchReportStatus.Rejected, (await SendAsync()).Status);
            await SetBattleSessionItemsAsync(server, session, roomId, session.SessionId, cancellationToken);
            await server.SetSessionItemAsync(session, "matchId", GameSessionItemValue.FromString(report.MatchId), cancellationToken);
            Assert.Equal(MatchReportStatus.Rejected, (await SendAsync()).Status);
            var ready = await runtime.AskAsync<RoomActor, RoomSettlementResult>(roomActorId, (actor, _) =>
                actor.SetReadyAsync(new RoomPlayerReadyRequest
                {
                    UserId = "player-1", RoomId = roomId, IsReady = true,
                    RealtimeSessionId = session.SessionId, UpdatedAtUtc = DateTime.UtcNow
                }), cancellationToken);
            Assert.True(ready.Succeeded, ready.Message);
            if (rank == 1)
            {
                var reply = await SendAsync();
                Assert.Equal(MatchReportStatus.Committed, reply.Status);
                Assert.Equal((report.RoomId, report.MatchId), (reply.RoomId, reply.MatchId));
            }
            else
            {
                await hotfix.Invoker.InvokeAsync<IBattleService, BattleServiceCall<FrameSyncMatchResult>>(
                    3, await CreateCallAsync(), cancellationToken);
            }
        }

        var persisted = await store.LoadAsync("player-1", cancellationToken);
        Assert.Equal(rank == 1 ? 1 : 0, persisted!.WinCount);
        Assert.Equal(rank == 1 ? 10 : 0, persisted.VictoryPoints);
        await using var connection = await provider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        Assert.Equal(rank == 1 ? 2 : 0, await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM agar_user_settlements"));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (runtime.GetState(roomActorId) != ActorState.Dead)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task Matchmaking_pauses_until_failed_room_rollback_cleanup_succeeds()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var placement = new RetryableDestroyPlacementService();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        services.RemoveAll<IActorPlacementService>();
        services.AddSingleton<IActorPlacementService>(placement);

        await using var provider = services.BuildReadyServiceProvider(cancellationToken);
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorIdentity.Create<MatchmakingActor, MatchmakingQueueId>(
            new MatchmakingQueueId("default"));
        await provider.GetRequiredService<ActorActivationCatalog>()
            .EnsureAsync<MatchmakingActor>(actorId, cancellationToken);
        await runtime.TellAsync<MatchmakingActor>(
            actorId,
            static (actor, _) =>
            {
                SetPendingRoomCleanupId(actor, "room-pending-cleanup");
                return default;
            },
            cancellationToken);

        await runtime.TellAsync<MatchmakingActor>(
            actorId,
            (actor, _) => actor.RunTickAsync(new MatchmakingTickRequest { ObservedAtUtc = DateTime.UtcNow }),
            cancellationToken);
        Assert.Equal(1, placement.DestroyAttempts);
        Assert.Equal(
            "room-pending-cleanup",
            await runtime.AskAsync<MatchmakingActor, string>(
                actorId,
                static (actor, _) => new ValueTask<string>(GetPendingRoomCleanupId(actor)),
                cancellationToken));

        placement.AllowDestroy = true;
        await runtime.TellAsync<MatchmakingActor>(
            actorId,
            (actor, _) => actor.RunTickAsync(new MatchmakingTickRequest { ObservedAtUtc = DateTime.UtcNow }),
            cancellationToken);
        Assert.Equal(2, placement.DestroyAttempts);
        Assert.Equal(
            "",
            await runtime.AskAsync<MatchmakingActor, string>(
                actorId,
                static (actor, _) => new ValueTask<string>(GetPendingRoomCleanupId(actor)),
                cancellationToken));
    }

    private static PlayerRoomAssignment BuildAssignment(string userId, string roomId, string matchId, int seatIndex)
    {
        return new PlayerRoomAssignment
        {
            UserId = userId,
            SessionToken = $"token-{userId}",
            ConnectionId = $"connection-{userId}",
            RoomId = roomId,
            MatchId = matchId,
            SeatIndex = seatIndex,
            AssignedAtUtc = DateTime.UtcNow
        };
    }

    private sealed class RetryableDestroyPlacementService : IActorPlacementService
    {
        public bool AllowDestroy { get; set; }

        public int DestroyAttempts { get; private set; }

        public ValueTask<ActorPlacementResult> PlaceAsync<TActor, TKey>(
            TKey key,
            ActorPlacementCreateMode createMode,
            CancellationToken cancellationToken = default)
            where TActor : class, IActor
            where TKey : notnull => throw new NotSupportedException();

        public ValueTask DestroyAsync<TActor>(ActorId actorId, CancellationToken cancellationToken = default)
            where TActor : class, IActor
        {
            DestroyAttempts++;
            if (!AllowDestroy)
            {
                throw new ActorPlacementException(
                    typeof(TActor),
                    actorId,
                    "Cleanup is temporarily unavailable.");
            }

            return default;
        }
    }

    private static string GetPendingRoomCleanupId(MatchmakingActor actor)
    {
        return (string)typeof(MatchmakingActor)
            .GetField("PendingRoomCleanupId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(actor)!;
    }

    private static void SetPendingRoomCleanupId(MatchmakingActor actor, string roomId)
    {
        typeof(MatchmakingActor)
            .GetField("PendingRoomCleanupId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(actor, roomId);
    }

    private static async Task<BattleInputContext> CreateBattleInputContextAsync(
        string roomId,
        CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        new global::GeneratedHotfixActorRegistration().Register(services);
        services.AddGeneratedActorSelectorTestDependencies();
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "gateway-1" }
        });

        var provider = services.BuildReadyServiceProvider(cancellationToken);
        var actors = provider.GetRequiredService<IActorRuntime>();
        var hotfixRuntime = await TestHotfix.LoadCurrentRuntimeAsync(provider, cancellationToken);
        await CreateReadyStartedRoomAsync(provider, roomId, cancellationToken);
        var gameServer = provider.GetRequiredService<ILakonaGameServer>();
        var session = await gameServer
            .StartSessionAsync("player-1", "battle-connection-1", cancellationToken)
            .ConfigureAwait(false);
        return new BattleInputContext(provider, hotfixRuntime, actors, gameServer, session, roomId);
    }

    private static async Task CreateReadyStartedRoomAsync(
        IServiceProvider services,
        string roomId,
        CancellationToken cancellationToken)
    {
        var actors = services.GetRequiredService<IActorRuntime>();
        var hosting = services.GetRequiredService<ActorActivationCatalog>();
        await hosting.EnsureAsync<RoomActor>(ActorIdentity.Create<RoomActor, RoomId>(new RoomId(roomId)), cancellationToken);
        await TestHotfix.CreateRoomAsync(
            services,
            actors,
            roomId,
            new RoomCreateRequest
            {
                RoomId = roomId,
                MatchId = "match-1",
                CreatedByUserId = "player-1",
                CreatedAtUtc = DateTime.UtcNow,
                Players = [BuildAssignment("player-1", roomId, "match-1", 0)]
            },
            cancellationToken);
        await actors.AskAsync<RoomActor, RoomSettlementResult>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId(roomId)),
            (actor, _) => actor.SetReadyAsync(new RoomPlayerReadyRequest
            {
                UserId = "player-1",
                RoomId = roomId,
                IsReady = true,
                RealtimeSessionId = "realtime-session-1",
                UpdatedAtUtc = DateTime.UtcNow
            }),
            cancellationToken);
    }

    private static async Task SetBattleSessionItemsAsync(
        ILakonaGameServer gameServer,
        GameSessionKey session,
        string roomId,
        string realtimeSessionId,
        CancellationToken cancellationToken)
    {
        await gameServer.SetSessionItemAsync(session, "roomId", GameSessionItemValue.FromString(roomId), cancellationToken);
        await gameServer.SetSessionItemAsync(session, "realtimeSessionId", GameSessionItemValue.FromString(realtimeSessionId), cancellationToken);
    }

    private static async Task SetBattleSessionItemsAsync(
        ILakonaGameServer gameServer,
        GameSessionKey session,
        BattleSessionItemsCase sessionItemsCase,
        string validRoomId,
        CancellationToken cancellationToken)
    {
        switch (sessionItemsCase)
        {
            case BattleSessionItemsCase.Missing:
                return;
            case BattleSessionItemsCase.BlankRoomId:
                await SetBattleSessionItemsAsync(gameServer, session, "", "realtime-session-1", cancellationToken);
                return;
            case BattleSessionItemsCase.BlankRealtimeSessionId:
                await SetBattleSessionItemsAsync(gameServer, session, validRoomId, "", cancellationToken);
                return;
            case BattleSessionItemsCase.WrongKindRoomId:
                await gameServer.SetSessionItemAsync(session, "roomId", GameSessionItemValue.FromBoolean(true), cancellationToken);
                await gameServer.SetSessionItemAsync(session, "realtimeSessionId", GameSessionItemValue.FromString("realtime-session-1"), cancellationToken);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(sessionItemsCase), sessionItemsCase, "Unknown session item case.");
        }
    }

    private static async Task<SubmittedInputState> InvokeBattleInputAndReadAsync(
        BattleInputContext context,
        float moveX,
        float moveY,
        int lastReceivedServerTick,
        CancellationToken cancellationToken)
    {
        var sessionItems = await context.GameServer.GetSessionItemsAsync(context.Session, cancellationToken);
        var call = new BattleServiceCall<InputMessage>(
            new InputMessage
            {
                MoveX = moveX,
                MoveY = moveY,
                LastReceivedServerTick = lastReceivedServerTick
            },
            "battle-connection-1",
            context.Session,
            sessionItems,
            context.HotfixRuntime.HotfixServices,
            context.Actors,
            context.GameServer);

        await context.HotfixRuntime.Invoker
            .InvokeAsync<IBattleService, BattleServiceCall<InputMessage>>(
                2,
                call,
                cancellationToken);

        return await ReadRoomSubmittedInputAsync(context.Actors, context.RoomId, cancellationToken);
    }

    private static ValueTask<SubmittedInputState> ReadRoomSubmittedInputAsync(
        IActorRuntime actors,
        string roomId,
        CancellationToken cancellationToken)
    {
        return actors.AskAsync<RoomActor, SubmittedInputState>(
            ActorIdentity.Create<RoomActor, RoomId>(new RoomId(roomId)),
            (actor, _) =>
            {
                var state = GetRoomState(actor);
                var player = state.Players.Single(player => string.Equals(player.UserId, "player-1", StringComparison.Ordinal));
                return new ValueTask<SubmittedInputState>(new SubmittedInputState(player.InputX, player.InputY, player.LastReceivedServerTick));
            },
            cancellationToken);
    }

    private static RoomState GetRoomState(RoomActor actor)
    {
        var stateField = typeof(RoomActor).GetField("State", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (RoomState)stateField.GetValue(actor)!;
    }

    private static ClusterMembershipSnapshot CreateDataMembership()
    {
        var cluster = new ClusterIncarnationId(Guid.NewGuid());
        var member = new ClusterMember(
            new NodeReference(cluster, new NodeId("gateway-1"), new NodeIncarnationId(Guid.NewGuid())),
            ClusterMemberState.Active,
            new NodeEndpoint("tcp://127.0.0.1:21001"),
            labels: null,
            actorHosts: [],
            startupActors: [new StartupActorDescriptor(
                "leaderboard",
                $"startup:v1:{typeof(LeaderboardActor).FullName}:{typeof(LeaderboardId).FullName}",
                "hotfix"),
                new StartupActorDescriptor(
                    "matchmaking",
                    $"startup:v1:{typeof(MatchmakingActor).FullName}:{typeof(MatchmakingQueueId).FullName}",
                    "hotfix")]);
        return new ClusterMembershipSnapshot(cluster, new MembershipViewId(1), [member]);
    }

    private sealed class FixedMembership(ClusterMembershipSnapshot current) : IClusterMembership
    {
        public ClusterMembershipSnapshot Current { get; } = current;

        public ValueTask<ClusterMembershipSnapshot> WaitForChangeAsync(
            MembershipViewId after,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<ClusterMembershipSnapshot>(Current);
        }
    }

    private sealed class StateStoreRemoteActorInvoker : IRemoteActorInvoker
    {
        private readonly IActorDirectory _directory;

        public StateStoreRemoteActorInvoker(IActorDirectory directory)
        {
            _directory = directory;
        }

        public async ValueTask<RemoteActorInvocationResult> AskAsync(
            RemoteActorInvocation invocation,
            CancellationToken cancellationToken = default)
        {
            if (IsBehaviorMethod(invocation, "LoginAndAttachAsync"))
            {
                if (!await IsRegisteredOnExpectedNodeAsync(invocation, cancellationToken).ConfigureAwait(false))
                {
                    return RemoteActorInvocationResult.Failed(
                        RemoteActorStatus.HandlerUnavailable,
                        $"User actor {invocation.ActorId.Value} was not created on {invocation.Node.Value}.");
                }

                _ = invocation.GetRequest<UserLoginAndAttachRequest>();
                var result = new UserLoginResult
                {
                    UserId = invocation.ActorId.Value,
                    SessionToken = $"token-{invocation.ActorId.Value}",
                    LoginCount = 1,
                    LastLoginAtUtc = DateTime.UtcNow
                };
                return RemoteActorInvocationResult.Replied(result);
            }

            if (IsBehaviorMethod(invocation, "GetLeaderboardAsync"))
            {
                if (!await IsRegisteredOnExpectedNodeAsync(invocation, cancellationToken).ConfigureAwait(false))
                {
                    return RemoteActorInvocationResult.Failed(
                        RemoteActorStatus.HandlerUnavailable,
                        $"Leaderboard actor {invocation.ActorId.Value} was not created on {invocation.Node.Value}.");
                }

                var snapshot = new LeaderboardSnapshot
                {
                    PeriodStartLocalDate = "2026-06-22",
                    PeriodStartUtc = "2026-06-22",
                    SecondsUntilReset = 60,
                    Entries = []
                };
                return RemoteActorInvocationResult.Replied(snapshot);
            }

            return RemoteActorInvocationResult.Failed(
                RemoteActorStatus.HandlerUnavailable,
                $"Unexpected remote actor method {invocation.MethodName}.");
        }

        private async ValueTask<bool> IsRegisteredOnExpectedNodeAsync(
            RemoteActorInvocation invocation,
            CancellationToken cancellationToken)
        {
            var owner = await _directory.ResolveAsync(invocation.ActorId, cancellationToken)
                .ConfigureAwait(false);
            return owner is not null && owner.Node == invocation.Node;
        }

        private static bool IsBehaviorMethod(RemoteActorInvocation invocation, string methodName)
        {
            return invocation.MethodName.Contains($"|method:{methodName}|", StringComparison.Ordinal) ||
                invocation.MethodName.Contains($".{methodName}.", StringComparison.Ordinal) ||
                invocation.MethodName.EndsWith($".{methodName}", StringComparison.Ordinal) ||
                string.Equals(invocation.MethodName, methodName, StringComparison.Ordinal);
        }

        public ValueTask<RemoteActorInvocationResult> TellAsync(
            RemoteActorInvocation invocation,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<RemoteActorInvocationResult>(RemoteActorInvocationResult.Accepted());
        }
    }

    private sealed class CapturingPlayerCallback : IPlayerCallback
    {
        public void OnMatchmakingStatus(MatchmakingStatusUpdate matchmakingStatus)
        {
        }

        public void OnMatchProgress(MatchProgressUpdate update)
        {
        }
    }

    private sealed class CapturingBattleCallback : IBattleCallback
    {
        public void OnFrameSyncStarted(FrameSyncStart start)
        {
        }

        public void OnFrame(FrameSyncFrame frame)
        {
        }

        public void OnFrames(FrameSyncPush push)
        {
        }
    }

    private sealed record BattleInputContext(
        ServiceProvider Provider,
        HotfixRuntimeSnapshot HotfixRuntime,
        IActorRuntime Actors,
        ILakonaGameServer GameServer,
        GameSessionKey Session,
        string RoomId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
        }
    }

    private sealed record SubmittedInputState(float InputX, float InputY, int LastReceivedServerTick);

    public enum BattleSessionItemsCase
    {
        Missing,
        BlankRoomId,
        BlankRealtimeSessionId,
        WrongKindRoomId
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
            return new ValueTask<GameSessionKey>(new GameSessionKey(ownerKey, ownerKey));
        }

        public ValueTask<GameSessionKey> StartSessionAsync(
            string ownerKey,
            string connectionId,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameSessionKey>(new GameSessionKey(ownerKey, Guid.NewGuid().ToString("N")));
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
