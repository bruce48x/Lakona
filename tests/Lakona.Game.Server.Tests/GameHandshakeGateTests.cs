using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using Lakona.Rpc.Transport.Tcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class GameHandshakeGateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Deferred_session_binding_resumes_on_a_new_connection(bool reliablePush) =>
        WithBoundSessionAsync(reliablePush, async (provider, client, observer, session, firstId, ct) =>
        {
            var sessions = provider.GetRequiredService<IGameSessionRegistry>();
            var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.ConnectionStateChanged += change =>
            {
                if (change.PreviousState == LakonaGameConnectionState.Reconnecting &&
                    change.CurrentState == LakonaGameConnectionState.Connected)
                    reconnected.TrySetResult();
            };
            Assert.True(provider.GetRequiredService<GameHandshakeConnectionStateRegistry>().TryClose(firstId));
            await observer.FirstDisconnected.Task.WaitAsync(ct);
            await reconnected.Task.WaitAsync(ct);
            Assert.Equal(ClientSessionPhase.Active, client.Snapshot.Phase);
            Assert.Equal(session.SessionId, client.Snapshot.SessionId);
            var replacement = await sessions.GetConnectionIdAsync(session, ct);
            Assert.NotNull(replacement);
            Assert.NotEqual(firstId, replacement);
            Assert.Null(await sessions.GetCurrentSessionAsync(firstId, ct));
            Assert.Equal(session, await sessions.GetCurrentSessionAsync(replacement, ct));
            Assert.False(await sessions.IsReliableReplayPendingAsync(session, ct));
        });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task Tcp_termination_reconnects_only_if_the_client_missed_the_notice(bool notify, bool retain) =>
        WithBoundSessionAsync(true, async (provider, client, observer, session, _, ct) =>
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var events = 0;
            client.Disconnected += _ =>
            {
                Interlocked.Increment(ref events);
                disconnected.TrySetResult();
            };
            await provider.GetRequiredService<ILakonaGameServer>().TerminateSessionAsync(session,
                SessionTerminationReason.Policy, "original notice", new SessionTerminationOptions
                {
                    NotifyTimeout = notify ? TimeSpan.FromSeconds(3) : TimeSpan.Zero,
                    KeepTerminalStateForResume = retain
                }, ct);
            await disconnected.Task.WaitAsync(ct);
            Assert.Equal(LakonaGameConnectionState.Disconnected, client.ConnectionState);
            Assert.Equal(notify || retain ? ClientSessionPhase.Terminated : ClientSessionPhase.StateLost, client.Snapshot.Phase);
            if (notify)
            {
                Assert.Equal(SessionTerminationReason.Policy, client.Snapshot.Termination!.Reason);
                Assert.Equal("original notice", client.Snapshot.Termination.Message);
            }
            await client.DisposeAsync();
            Assert.Equal(1, events);
            Assert.Equal(notify ? 1 : 2, observer.Starts);
        });

    [Fact]
    public Task Tcp_failed_cursor_load_reports_the_original_error_and_rolls_back_the_binding()
    {
        var store = new FailingCursorStore();
        return WithUnboundSessionAsync(true, store, async (provider, client, observer, session, firstId, ct) =>
        {
            var server = provider.GetRequiredService<ILakonaGameServer>();
            var sessions = provider.GetRequiredService<IGameSessionRegistry>();
            var terminal = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += error => terminal.TrySetResult(error);
            var binding = server.BindSessionAsync(session, firstId, ct).AsTask();
            Assert.Same(store.Failure, await terminal.Task.WaitAsync(ct));
            Assert.Equal(ClientConnectionFailureKind.ReliablePushCursorLoadFailed, client.Snapshot.Failure!.Kind);
            Assert.Equal(store.Failure.Message, client.Snapshot.Failure.Message);
            Assert.Equal(LakonaGameConnectionState.Disconnected, client.ConnectionState);
            await observer.FirstDisconnected.Task.WaitAsync(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => binding.WaitAsync(ct));
            ct.ThrowIfCancellationRequested();
            Assert.Null(await sessions.GetCurrentSessionAsync(firstId, ct));
            Assert.Null(await sessions.GetConnectionIdAsync(session, ct));
            Assert.Equal(1, observer.Starts);
            Assert.Equal(1, store.Loads);
        });
    }

    private sealed class FailingCursorStore : IReliablePushCursorStore
    {
        public int Loads;
        public IOException Failure { get; } = new IOException("cursor unavailable");
        public ValueTask<long> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Loads);
            throw Failure;
        }
        public ValueTask SaveAsync(string sessionId, long sequence, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
        public ValueTask ClearAsync(string sessionId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
    }

    private static Task WithBoundSessionAsync(bool reliablePush,
        Func<IServiceProvider, LakonaGameClientLifecycle, RecordingRpcSessionLifecycleObserver,
            GameSessionKey, string, CancellationToken, Task> verify) =>
        WithUnboundSessionAsync(reliablePush, null, async (provider, client, observer, session, firstId, ct) =>
        {
            var server = provider.GetRequiredService<ILakonaGameServer>();
            var sessions = provider.GetRequiredService<IGameSessionRegistry>();
            await server.BindSessionAsync(session, firstId, ct);
            Assert.Equal(ClientSessionPhase.Active, client.Snapshot.Phase);
            Assert.Equal(session.SessionId, client.Snapshot.SessionId);
            Assert.Equal(reliablePush, await sessions.GetReliablePushPolicyAsync(session, ct));
            await verify(provider, client, observer, session, firstId, ct);
        });

    private static async Task WithUnboundSessionAsync(bool reliablePush, IReliablePushCursorStore? store,
        Func<IServiceProvider, LakonaGameClientLifecycle, RecordingRpcSessionLifecycleObserver,
            GameSessionKey, string, CancellationToken, Task> verify)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        await using var acceptor = new TcpConnectionAcceptor(0);
        var address = new Uri(acceptor.ListenAddress);
        var observer = new RecordingRpcSessionLifecycleObserver();
        var services = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddSingleton<IRpcSessionLifecycleObserver>(observer);
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp", Serializer = "json", Host = address.Host, Port = address.Port, ReliablePush = reliablePush
        };
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext("test", endpoint, builder, provider, [], ct));
        builder.UseAcceptor(acceptor);
        using var stopServer = new CancellationTokenSource();
        var serverTask = builder.Build().RunAsync(stopServer.Token).AsTask();

        try
        {
            await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
                () => new TcpTransport(address.Host, address.Port), new JsonRpcSerializer()) { ReliablePushCursorStore = store });
            var server = provider.GetRequiredService<ILakonaGameServer>();
            var session = await server.StartSessionAsync("player-a", ct);
            await client.ConnectAsync(ct);
            var firstId = await observer.FirstStarted.Task.WaitAsync(ct);
            await verify(provider, client, observer, session, firstId, ct);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ReplayPendingBlocksBusinessButAllowsRecoveryTraffic()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = new InMemoryGameSessionRegistry();
        var session = await registry.StartNewSessionAsync("player-a", ct);
        await registry.SetReliablePushPolicyAsync(session, true, ct);
        await registry.BindSessionAsync(session, "old", ct);
        await registry.MarkConnectionDisconnectedAsync("old", ct);
        await registry.BindSessionAsync(session, "new", ct);
        var states = new GameHandshakeConnectionStateRegistry();
        using var slots = new SemaphoreSlim(0, 1);
        await using var lease = states.RegisterPending("new", TimeSpan.FromSeconds(30), slots,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        states.MarkComplete("new");
        var gate = new GameHandshakeRpcGate(states, registry);
        var connection = new RpcConnectionInfo("new");
        var rejected = await gate.EvaluateAsync(new RpcSessionRequestGateContext(connection, 1, 1), ct);
        Assert.False(rejected.Allowed);
        Assert.Equal("ReliableReplayPending", rejected.ErrorMessage);
        Assert.True((await gate.EvaluateAsync(new RpcSessionRequestGateContext(connection, 0, 1), ct)).Allowed);
        await registry.MarkReliableReplayReadyAsync(session, ct);
        Assert.True((await gate.EvaluateAsync(new RpcSessionRequestGateContext(connection, 1, 1), ct)).Allowed);
    }

    [Fact]
    public async Task Server_termination_notifies_disconnects_and_releases_endpoint_capacity()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var firstClientTransport, out var firstServerTransport);
        LoopbackTransport.CreatePair(out var secondClientTransport, out var secondServerTransport);
        await using var acceptor = new GatedConnectionAcceptor(firstServerTransport, secondServerTransport);
        var lifecycle = new RecordingRpcSessionLifecycleObserver();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        var services = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddSingleton<IRpcSessionLifecycleObserver>(lifecycle)
            .AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer(configuration);
        services.UseReadySingleNodeMembership("node-a");
        await using var provider = services.BuildServiceProvider();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = [],
            ConnectionLimits = new LakonaGameEndpointConnectionLimitsOptions
            {
                MaxActiveConnections = 1,
                MaxPendingHandshakes = 1,
                HandshakeTimeout = TimeSpan.FromSeconds(5)
            }
        };
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext(
                "test",
                endpoint,
                builder,
                provider,
                [],
                cancellationToken));
        builder.UseAcceptor(acceptor);
        using var stopServer = new CancellationTokenSource();
        var serverTask = builder.Build().RunAsync(stopServer.Token).AsTask();
        await using var firstClient = new RpcClientRuntime(firstClientTransport, serializer);
        var firstDisconnected = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        firstClient.Disconnected += error => firstDisconnected.TrySetResult(error);
        var terminationNotice = SessionTerminationNoticeCapture.Register(firstClient);

        try
        {
            await firstClient.StartAsync(cancellationToken);
            await CompleteHandshakeAsync(firstClient, cancellationToken);
            var firstConnectionId = await lifecycle.FirstStarted.Task
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            var session = await provider.GetRequiredService<ILakonaGameServer>()
                .StartSessionAsync("player-a", firstConnectionId, cancellationToken);

            await provider.GetRequiredService<ILakonaGameServer>().TerminateSessionAsync(
                session,
                SessionTerminationReason.Policy,
                message: "Removed by server policy.",
                options: new SessionTerminationOptions
                {
                    NotifyTimeout = TimeSpan.FromSeconds(1),
                    KeepTerminalStateForResume = false
                },
                cancellationToken: cancellationToken);

            var notice = await terminationNotice
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            await firstDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            await lifecycle.FirstDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            acceptor.ReleaseSecond();
            await using var secondClient = new RpcClientRuntime(secondClientTransport, serializer);
            await secondClient.StartAsync(cancellationToken);
            var hello = await CompleteHandshakeAsync(secondClient, cancellationToken);

            Assert.Equal(SessionTerminationReason.Policy, notice.Reason);
            Assert.Equal("Removed by server policy.", notice.Message);
            Assert.Equal(GameClientHello.CurrentProtocolVersion, hello.SelectedProtocolVersion);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }


    [Fact]
    public async Task Retained_termination_is_reported_by_the_framework_recovery_handshake()
    {
        var services = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var session = await server.StartSessionAsync(
            "player-a",
            "connection-a",
            TestContext.Current.CancellationToken);
        var tickets = provider.GetRequiredService<IGameSessionResumeTicketStore>();
        var ticket = await tickets.IssueAsync(
            session,
            "legacy",
            TestContext.Current.CancellationToken);

        await server.TerminateSessionAsync(
            session,
            SessionTerminationReason.Policy,
            options: new SessionTerminationOptions
            {
                NotifyTimeout = TimeSpan.Zero,
                KeepTerminalStateForResume = true
            },
            cancellationToken: TestContext.Current.CancellationToken);

        var recovery = await provider.GetRequiredService<IGameSessionHandshakeRecoveryService>()
            .RecoverAsync(
                ticket,
                "connection-b",
                "legacy",
                TestContext.Current.CancellationToken);

        Assert.Equal(GameSessionRecoveryStatus.Terminated, recovery.Status);
    }

    [Fact]
    public async Task Connection_without_game_handshake_is_closed_at_endpoint_deadline()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var acceptor = new SingleConnectionAcceptor(serverTransport);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        await using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = [],
            ConnectionLimits = new LakonaGameEndpointConnectionLimitsOptions
            {
                MaxActiveConnections = 2,
                MaxPendingHandshakes = 1,
                HandshakeTimeout = TimeSpan.FromMilliseconds(50)
            }
        };
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext(
                "test",
                endpoint,
                builder,
                provider,
                [],
                cancellationToken));
        builder.UseAcceptor(acceptor);
        using var stopServer = new CancellationTokenSource();
        var serverTask = builder.Build().RunAsync(stopServer.Token).AsTask();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        var disconnected = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += error => disconnected.TrySetResult(error);

        try
        {
            await client.StartAsync(cancellationToken);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    [Fact]
    public async Task Endpoint_rejects_connections_beyond_pending_handshake_budget()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var firstClientTransport, out var firstServerInnerTransport);
        LoopbackTransport.CreatePair(out var rejectedClientTransport, out var rejectedServerInnerTransport);
        var firstServerTransport = new TrackingTransport(firstServerInnerTransport);
        var rejectedServerTransport = new TrackingTransport(rejectedServerInnerTransport);
        await using var acceptor = new QueueConnectionAcceptor(
            firstServerTransport,
            rejectedServerTransport);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        await using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = [],
            ConnectionLimits = new LakonaGameEndpointConnectionLimitsOptions
            {
                MaxActiveConnections = 2,
                MaxPendingHandshakes = 1,
                HandshakeTimeout = TimeSpan.FromSeconds(5)
            }
        };
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext(
                "test",
                endpoint,
                builder,
                provider,
                [],
                cancellationToken));
        builder.UseAcceptor(acceptor);
        using var stopServer = new CancellationTokenSource();
        var serverTask = builder.Build().RunAsync(stopServer.Token).AsTask();
        await using var firstClient = new RpcClientRuntime(firstClientTransport, serializer);
        await using var rejectedClient = new RpcClientRuntime(rejectedClientTransport, serializer);
        var rejected = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        rejectedClient.Disconnected += error => rejected.TrySetResult(error);

        try
        {
            await firstClient.StartAsync(cancellationToken);
            await rejectedClient.StartAsync(cancellationToken);
            await rejected.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            Assert.True(rejectedServerTransport.Disposed.Task.IsCompletedSuccessfully);
            Assert.False(firstServerTransport.Disposed.Task.IsCompleted);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    [Fact]
    public async Task Raw_handshake_with_unsupported_protocol_returns_bad_request()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var acceptor = new SingleConnectionAcceptor(serverTransport);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        var builder = RpcServerHostBuilder.Create();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = []
        };
        var configurator = new LakonaEndpointRpcServerConfigurator(endpoint);
        configurator.Configure(new LakonaGameServerRpcContext(
            "test",
            endpoint,
            builder,
            provider,
            [],
            cancellationToken));
        builder.UseAcceptor(acceptor);

        var host = builder.Build();
        using var stopServer = new CancellationTokenSource();
        var serverTask = host.RunAsync(stopServer.Token).AsTask();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync(cancellationToken);

        try
        {
            var helloPayload = LakonaInternalCodec.EncodeGameClientHello(
                new GameClientHello
                {
                    ProtocolVersion = 99
                });

            var failure = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CallRawAsync(
                        GameHandshakeRpcIds.ServiceId,
                        GameHandshakeRpcIds.HandshakeMethodId,
                        helloPayload,
                        cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

            Assert.Equal(RpcStatus.BadRequest, failure.Status);
            Assert.Equal("Unsupported Lakona game handshake. Reliable push requires protocol version 2.", failure.ErrorMessage);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    [Fact]
    public async Task Handshake_service_failure_returns_handler_error()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var acceptor = new SingleConnectionAcceptor(serverTransport);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddSingleton<IGameHandshakeService, ThrowingHandshakeService>()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        var builder = RpcServerHostBuilder.Create();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = []
        };
        var configurator = new LakonaEndpointRpcServerConfigurator(endpoint);
        configurator.Configure(new LakonaGameServerRpcContext(
            "test",
            endpoint,
            builder,
            provider,
            [],
            cancellationToken));
        builder.UseAcceptor(acceptor);

        var host = builder.Build();
        using var stopServer = new CancellationTokenSource();
        var serverTask = host.RunAsync(stopServer.Token).AsTask();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync(cancellationToken);

        try
        {
            var helloPayload = LakonaInternalCodec.EncodeGameClientHello(
                new GameClientHello
                {
                    ProtocolVersion = GameClientHello.CurrentProtocolVersion
                });

            var failure = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CallRawAsync(
                        GameHandshakeRpcIds.ServiceId,
                        GameHandshakeRpcIds.HandshakeMethodId,
                        helloPayload,
                        cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

            Assert.Equal(RpcStatus.InternalError, failure.Status);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    [Fact]
    public async Task Heartbeat_invalid_server_reply_returns_handler_error()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var acceptor = new SingleConnectionAcceptor(serverTransport);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        using var provider = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddSingleton<IGameHeartbeatService, InvalidHeartbeatService>()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        var builder = RpcServerHostBuilder.Create();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = []
        };
        var configurator = new LakonaEndpointRpcServerConfigurator(endpoint);
        configurator.Configure(new LakonaGameServerRpcContext(
            "test",
            endpoint,
            builder,
            provider,
            [],
            cancellationToken));
        builder.UseAcceptor(acceptor);

        var host = builder.Build();
        using var stopServer = new CancellationTokenSource();
        var serverTask = host.RunAsync(stopServer.Token).AsTask();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync(cancellationToken);

        try
        {
            var helloPayload = LakonaInternalCodec.EncodeGameClientHello(
                new GameClientHello
                {
                    ProtocolVersion = GameClientHello.CurrentProtocolVersion
                });
            using var _ = await client.CallRawAsync(
                    GameHandshakeRpcIds.ServiceId,
                    GameHandshakeRpcIds.HandshakeMethodId,
                    helloPayload,
                    cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            var heartbeatPayload = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest());
            var failure = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CallRawAsync(
                        GameHeartbeatRpcIds.ServiceId,
                        GameHeartbeatRpcIds.HeartbeatMethodId,
                        heartbeatPayload,
                        cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));

            Assert.Equal(RpcStatus.InternalError, failure.Status);
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Business_rpc_requires_a_handshake_and_healthy_listeners(bool handlerFails, bool failListener)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var serializer = new FrameworkDtoRejectingSerializer(new JsonRpcSerializer());
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var acceptor = new SingleConnectionAcceptor(serverTransport);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "node-a"
            })
            .Build();
        await using var provider = new ServiceCollection()
            .AddSingleton<RpcServiceExceptionHandler>(failure => failure.MethodName == "Echo" ? "mapped" : null)
            .AddTestEndpointRuntimes()
            .AddLogging()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        var builder = RpcServerHostBuilder.Create();
        var endpoint = new LakonaGameEndpointOptions
        {
            Transport = "tcp",
            Serializer = "json",
            RpcServices = [],
            ConnectionLimits = new LakonaGameEndpointConnectionLimitsOptions
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5)
            }
        };
        var configurator = new LakonaEndpointRpcServerConfigurator(
            endpoint,
            (registry, _) => registry.RegisterSingleton(10, new object(), "Business")
                .Register<string, string>(1, (_, value, _) => handlerFails
                    ? throw new InvalidOperationException("Echo failed.")
                    : new ValueTask<string>(value + ":ok"), "Echo"));
        configurator.Configure(new LakonaGameServerRpcContext(
            "test",
            endpoint,
            builder,
            provider,
            [],
            cancellationToken));
        builder.UseAcceptor(acceptor);

        var host = builder.Build();
        using var stopServer = new CancellationTokenSource();
        var serverTask = host.RunAsync(stopServer.Token).AsTask();
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync(cancellationToken);

        try
        {
            var before = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CallAsync(new RpcMethod<string, string>(10, 1), "before", cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.Equal(RpcStatus.BadRequest, before.Status);
            Assert.Equal("HandshakeRequired", before.ErrorMessage);

            var heartbeatBeforePayload = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest());
            var heartbeatBefore = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.CallRawAsync(
                        GameHeartbeatRpcIds.ServiceId,
                        GameHeartbeatRpcIds.HeartbeatMethodId,
                        heartbeatBeforePayload,
                        cancellationToken)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
            Assert.Equal(RpcStatus.BadRequest, heartbeatBefore.Status);
            Assert.Equal("HandshakeRequired", heartbeatBefore.ErrorMessage);

            var helloPayload = LakonaInternalCodec.EncodeGameClientHello(
                new GameClientHello
                {
                    ProtocolVersion = GameClientHello.CurrentProtocolVersion,
                    ResumeTicket = "unknown-framework-ticket"
                });
            using var helloFrame = await client.CallRawAsync(
                    GameHandshakeRpcIds.ServiceId,
                    GameHandshakeRpcIds.HandshakeMethodId,
                    helloPayload,
                    cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            var hello = LakonaInternalCodec.DecodeGameServerHello(helloFrame.Memory);

            Assert.Equal(GameClientHello.CurrentProtocolVersion, hello.SelectedProtocolVersion);
            Assert.Equal(GameSessionRecoveryStatus.StateLost, hello.Recovery.Status);

            var heartbeatPayload = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest());
            using var heartbeatFrame = await client.CallRawAsync(
                    GameHeartbeatRpcIds.ServiceId,
                    GameHeartbeatRpcIds.HeartbeatMethodId,
                    heartbeatPayload,
                    cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            var heartbeat = LakonaInternalCodec.DecodeGameHeartbeatReply(heartbeatFrame.Memory);

            Assert.Equal(GameHeartbeatStatus.Ok, heartbeat.Status);

            var after = client.CallAsync(new RpcMethod<string, string>(10, 1), "after", cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            if (handlerFails)
            {
                var error = await Assert.ThrowsAsync<RpcException>(() => after);
                Assert.Equal(RpcStatus.InternalError, error.Status);
            }
            else
            {
                Assert.Equal("after:ok", await after);
            }

            if (failListener)
            {
                Assert.True(provider.GetRequiredService<LakonaServerReadinessState>()
                    .TryMarkListenerFailed("other-listener", "test://failed", new IOException("accept failed")));
                var denied = await Assert.ThrowsAsync<RpcException>(() => client.CallAsync(
                    new RpcMethod<string, string>(10, 1), "after failure", cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken));
                Assert.Equal(RpcStatus.InternalError, denied.Status);
                Assert.Equal("NodeUnavailable", denied.ErrorMessage);
                using var lastHeartbeat = await client.CallRawAsync(GameHeartbeatRpcIds.ServiceId,
                    GameHeartbeatRpcIds.HeartbeatMethodId, heartbeatPayload, cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                Assert.Equal(GameHeartbeatStatus.Ok, LakonaInternalCodec.DecodeGameHeartbeatReply(lastHeartbeat.Memory).Status);
            }
        }
        finally
        {
            stopServer.Cancel();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    private sealed class ThrowingHandshakeService : IGameHandshakeService
    {
        public ValueTask<GameServerHello> HandshakeAsync(
            GameClientHello hello,
            string endpointTransport,
            string endpointSerializer,
            bool reliablePush,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Handshake service failed.");
        }
    }

    private static async ValueTask<GameServerHello> CompleteHandshakeAsync(
        RpcClientRuntime client,
        CancellationToken cancellationToken)
    {
        var payload = LakonaInternalCodec.EncodeGameClientHello(
            new GameClientHello { ProtocolVersion = GameClientHello.CurrentProtocolVersion });
        using var frame = await client.CallRawAsync(
                GameHandshakeRpcIds.ServiceId,
                GameHandshakeRpcIds.HandshakeMethodId,
                payload,
                cancellationToken)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        return LakonaInternalCodec.DecodeGameServerHello(frame.Memory);
    }

    private sealed class RecordingRpcSessionLifecycleObserver : IRpcSessionLifecycleObserver
    {
        private int _starts;
        public int Starts => Volatile.Read(ref _starts);
        public TaskCompletionSource<string> FirstStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstDisconnected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSessionStartedAsync(
            RpcSessionLifecycleContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _starts);
            FirstStarted.TrySetResult(context.ConnectionId);
            return default;
        }

        public ValueTask OnSessionDisconnectedAsync(
            RpcSessionLifecycleContext context,
            Exception? error,
            CancellationToken cancellationToken = default)
        {
            FirstDisconnected.TrySetResult();
            return default;
        }
    }

    private sealed class InvalidHeartbeatService : IGameHeartbeatService
    {
        public ValueTask<GameHeartbeatReply> HeartbeatAsync(
            string connectionId,
            GameHeartbeatRequest request,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<GameHeartbeatReply>(new GameHeartbeatReply
            {
                Status = (GameHeartbeatStatus)999
            });
        }
    }

    private sealed class FrameworkDtoRejectingSerializer(IRpcSerializer inner) : IRpcSerializer
    {
        public void Serialize<T>(
            System.Buffers.IBufferWriter<byte> destination,
            T value)
        {
            RejectFrameworkDto<T>();
            inner.Serialize(destination, value);
        }

        public T Deserialize<T>(ReadOnlySpan<byte> data)
        {
            RejectFrameworkDto<T>();
            return inner.Deserialize<T>(data);
        }

        public T Deserialize<T>(ReadOnlyMemory<byte> data)
        {
            RejectFrameworkDto<T>();
            return inner.Deserialize<T>(data);
        }

        private static void RejectFrameworkDto<T>()
        {
            var type = typeof(T);
            if (type == typeof(GameClientHello) ||
                type == typeof(GameServerHello) ||
                type == typeof(GameHeartbeatRequest) ||
                type == typeof(GameHeartbeatReply))
            {
                throw new InvalidOperationException("Framework DTOs must use LakonaInternalCodec.");
            }
        }
    }

    private sealed class SingleConnectionAcceptor(ITransport transport) : IRpcConnectionAcceptor
    {
        private int _accepted;

        public string ListenAddress => "loopback://handshake-test";

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref _accepted, 1) == 0)
            {
                await transport.ConnectAsync(ct).ConfigureAwait(false);
                return new RpcAcceptedConnection(transport, "loopback");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new OperationCanceledException(ct);
        }

        public ValueTask DisposeAsync()
        {
            return default;
        }
    }

    private sealed class QueueConnectionAcceptor(params ITransport[] transports) : IRpcConnectionAcceptor
    {
        private readonly Queue<ITransport> _transports = new(transports);

        public string ListenAddress => "loopback://queue";

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (_transports.Count > 0)
                return new RpcAcceptedConnection(_transports.Dequeue(), "loopback");

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("Unreachable acceptor continuation.");
        }

        public ValueTask DisposeAsync()
        {
            return default;
        }
    }

    private sealed class GatedConnectionAcceptor(
        ITransport first,
        ITransport second) : IRpcConnectionAcceptor
    {
        private readonly TaskCompletionSource releaseSecond =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int accepted;

        public string ListenAddress => "loopback://gated";

        public void ReleaseSecond()
        {
            releaseSecond.TrySetResult();
        }

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            var index = Interlocked.Increment(ref accepted);
            if (index == 1)
            {
                await first.ConnectAsync(ct).ConfigureAwait(false);
                return new RpcAcceptedConnection(first, "first-loopback");
            }
            if (index == 2)
            {
                await releaseSecond.Task.WaitAsync(ct).ConfigureAwait(false);
                await second.ConnectAsync(ct).ConfigureAwait(false);
                return new RpcAcceptedConnection(second, "second-loopback");
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable acceptor continuation.");
        }

        public ValueTask DisposeAsync()
        {
            return default;
        }
    }

    private sealed class TrackingTransport(ITransport inner) : ITransport
    {
        private int _disposed;

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConnected => Volatile.Read(ref _disposed) == 0;

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            return inner.ConnectAsync(ct);
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return inner.SendFrameAsync(frame, ct);
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return inner.ReceiveFrameAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            await inner.DisposeAsync();
            Disposed.TrySetResult();
        }
    }
}
