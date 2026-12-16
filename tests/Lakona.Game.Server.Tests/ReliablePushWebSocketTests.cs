using System.Net;
using System.Net.Sockets;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Client;
using Lakona.Game.Client.Sessions;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class ReliablePushWebSocketTests
{
    [Theory]
    [InlineData(3)]
    [InlineData(257)]
    public async Task One_long_rpc_then_another_push_then_resume_only_the_missing_suffix(int missed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var endpoint = new LakonaGameEndpointOptions
        {
            Host = "127.0.0.1", Port = port, Path = "/ws", Transport = "websocket",
            Serializer = "memorypack", ReliablePush = true, RpcServices = []
        };
        await using var acceptor = await WsConnectionAcceptor.CreateAsync(port, "/ws", ct);
        var services = new ServiceCollection()
            .AddLakonaEndpointTransport("websocket", _ => acceptor)
            .AddLakonaEndpointSerializer("memorypack", () => new MemoryPackRpcSerializer())
            .AddLogging()
            .AddSingleton(new ClusterRpcChannel())
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]));
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var binder = new Binder();
        provider.GetRequiredService<GameSessionCallbackProxyRegistry>().Add(binder);
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext("test", endpoint, builder, provider, [], ct));
        var server = provider.GetRequiredService<ILakonaGameServer>();
        var sessions = provider.GetRequiredService<IGameSessionRegistry>();
        var runtime = provider.GetRequiredService<IReliablePushRuntime>();
        var notifications = provider.GetRequiredService<IClientNotifications>();
        var key = await server.StartSessionAsync("player", ct);
        var sent = 0;
        builder.ServiceRegistry.RegisterRaw(100, 1, async (connection, _, _, token) =>
        {
            await server.BindSessionAsync(key, connection.ConnectionId, token);
            return RpcRawResult.Ok(BitConverter.GetBytes(0));
        });
        builder.ServiceRegistry.RegisterRaw(100, 2, async (_, _, _, token) =>
        {
            var count = sent == 0 ? 1800 : 1;
            var target = notifications.ForSession<INotice>(key);
            for (var i = 0; i < count; i++)
            {
                // Only retry an unaccepted intent. A slow first write deterministically fills
                // the producer queue. No drain helper, client ACK or increased limits are used.
                var next = sent + 1;
                ClientNotificationStatus status;
                while ((status = target.EnqueueGenerated(200, 1, "Change", next)) == ClientNotificationStatus.Backpressure)
                {
                    if (binder.ReleaseFirstWrite.TrySetResult()) Assert.Equal(257, next);
                    await Task.Delay(1, token);
                }
                Assert.Equal(ClientNotificationStatus.Accepted, status);
                sent = next;
            }
            return RpcRawResult.Ok(BitConverter.GetBytes(sent));
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serving = builder.Build().RunAsync(stop.Token).AsTask();
        try
        {
            var scheduler = new PausedRecovery();
            var received = new List<int>();
            await using var client = new LakonaGameClientLifecycle(new LakonaGameClientOptions(
                () => new WsTransport(acceptor.ListenAddress), new MemoryPackRpcSerializer()) { RecoveryScheduler = scheduler },
                rpc => rpc.RegisterNotificationHandler(new RpcNotificationMethod<int>(200, 1), value =>
                {
                    received.Add(value);
                    return default;
                }));
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rejected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Disconnected += error => rejected.TrySetResult(error);
            client.ConnectionStateChanged += change =>
            {
                if (change.PreviousState == LakonaGameConnectionState.Reconnecting &&
                    change.CurrentState == LakonaGameConnectionState.Connected) recovered.TrySetResult();
            };
            await client.ConnectAsync(ct);
            Assert.True(client.ReliablePushEnabled);
            Assert.Equal(0, await client.Dispatcher.CallAsync(new RpcMethod<int, int>(100, 1), 0, ct));
            var connectionId = await sessions.GetConnectionIdAsync(key, ct);
            Assert.NotNull(connectionId);
            var method = new RpcMethod<int, int>(100, 2);
            Assert.Equal(1800, await client.Dispatcher.CallAsync(method, 0, ct));
            Assert.True(binder.ReleaseFirstWrite.Task.IsCompletedSuccessfully);
            Assert.Equal(1801, await client.Dispatcher.CallAsync(method, 0, ct));
            Assert.Equal(Enumerable.Range(1, 1801), received);
            Assert.Equal(1801, client.Snapshot.LastReliableSequence);
            Assert.Equal(connectionId, await sessions.GetConnectionIdAsync(key, ct));
            Assert.True(provider.GetRequiredService<GameHandshakeConnectionStateRegistry>().TryClose(connectionId));
            await scheduler.Paused.Task.WaitAsync(ct);
            while (await sessions.GetConnectionIdAsync(key, ct) is not null) await Task.Delay(10, ct);
            for (var i = 0; i < missed; i++)
                await runtime.PublishGeneratedAsync<INotice, int>(key, 200, 1, "Change", ++sent, ct);
            scheduler.Resume.SetResult();

            if (missed > 256)
            {
                var error = Assert.IsType<GameSessionRecoveryRejectedException>(await rejected.Task.WaitAsync(ct));
                Assert.Equal(GameSessionRecoveryStatus.StateRefreshRequired, error.Status);
                Assert.Equal(ClientSessionPhase.RefreshRequired, client.Snapshot.Phase);
                Assert.False(recovered.Task.IsCompleted);
                Assert.Equal(1801, binder.Writes);
                Assert.Null(await sessions.GetConnectionIdAsync(key, ct));
            }
            else
            {
                await recovered.Task.WaitAsync(ct);
                Assert.Equal(key.SessionId, client.Snapshot.SessionId);
                Assert.Equal(1802 + missed, await client.Dispatcher.CallAsync(method, 0, ct));
                Assert.Equal(Enumerable.Range(1, 1802 + missed), received);
                Assert.Equal(received.Count, binder.Writes);
                Assert.Equal(received.Count, client.Snapshot.LastReliableSequence);
            }
        }
        finally
        {
            stop.Cancel();
            await serving.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    private sealed class PausedRecovery : IGameSessionRecoveryScheduler
    {
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow;
        public TimeSpan GetDelay(int attempt) => TimeSpan.Zero;
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
        {
            if (delay != TimeSpan.Zero) return new(Task.Delay(delay, cancellationToken));
            Paused.TrySetResult();
            return new(Resume.Task.WaitAsync(cancellationToken));
        }
    }

    private interface INotice { }

    private sealed class Binder : LakonaRpcServiceBinder
    {
        public int Writes;
        public TaskCompletionSource ReleaseFirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Bind(LakonaGameServerRpcContext context) { }
        public override bool TryCreateCallback(Type type, RpcNotificationChannel channel, out object? callback)
        {
            callback = type == typeof(INotice) ? new Proxy(channel, this) : null;
            return callback is not null;
        }
    }

    private sealed class Proxy(RpcNotificationChannel channel, Binder binder) : INotice, IRpcNotificationDispatchTarget
    {
        public ValueTask DispatchNotificationAsync<T>(int serviceId, int methodId, T payload,
            RpcPushMetadata? metadata, CancellationToken cancellationToken = default) =>
            channel.SendAsync(serviceId, methodId, payload, metadata, cancellationToken);

        public async ValueTask DispatchEncodedNotificationAsync(int serviceId, int methodId, ReadOnlyMemory<byte> payload,
            RpcPushMetadata? metadata, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref binder.Writes) == 1)
                await binder.ReleaseFirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await channel.SendRawAsync(serviceId, methodId, payload, metadata, cancellationToken);
        }
    }
}
