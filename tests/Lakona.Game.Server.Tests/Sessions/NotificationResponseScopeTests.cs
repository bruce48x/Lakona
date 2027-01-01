using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Tests.Sessions;

public sealed class NotificationResponseScopeTests
{
    private const string Connection = "client";
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task A_late_login_cannot_drop_a_publication_after_response_waiting_has_started()
    {
        var ct = TestContext.Current.CancellationToken;
        var admission = new RpcSessionRequestGateContext(new RpcConnectionInfo(Connection), 1, 1);
        GameResponsePublications.Begin(admission, null);
        using var scope = new RpcResponsePublicationScope(Connection, admission);
        var release = Signal();
        RpcResponsePublicationScope.Register((_, token) => new ValueTask(release.Task.WaitAsync(token)));
        GameResponsePublications.Register(new GameSessionKey("player", "peer"),
            Task.FromResult(ClientNotificationStatus.Failed));
        var waiting = scope.WaitAsync(ct).AsTask();
        Assert.True(scope.IsClosed);
        GameResponsePublications.Bound(Connection, new GameSessionKey("player", "other"));
        release.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    [Theory]
    [InlineData("stable", false, false)]
    [InlineData("pending", false, false)]
    [InlineData("disconnect", false, false)]
    [InlineData("replacement", false, false)]
    [InlineData("replacement", true, true)]
    [InlineData("login", false, false)]
    [InlineData("login", true, true)]
    [InlineData("login-disconnect", false, false)]
    [InlineData("unbound", false, true)]
    [InlineData("internal", false, true)]
    [InlineData("other-login", false, true)]
    [InlineData("slow", false, false)]
    [InlineData("cancel", false, false)]
    public async Task Response_uses_the_request_origin_across_binding_changes(
        string scenario, bool failOrigin, bool expectError)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var services = new ServiceCollection().AddTestEndpointRuntimes();
        services.AddSingleton<IGameSessionEstablishedNotifier, NoopGameSessionEstablishedNotifier>();
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership();
        await using var provider = services.BuildServiceProvider();
        var sessions = provider.GetRequiredService<IGameSessionRegistry>();
        var game = provider.GetRequiredService<ILakonaGameServer>();
        var policies = provider.GetRequiredService<GameConnectionDeliveryPolicyRegistry>();
        policies.Set(Connection, false, "endpoint", "json");
        policies.Set("other", false, "endpoint", "json");
        var login = scenario is "login" or "login-disconnect";
        var bound = !login && scenario is not ("unbound" or "internal" or "other-login");
        var origin = await game.StartSessionAsync("player", ct);
        if (bound) await game.BindSessionAsync(origin, Connection, ct);
        var peer = await game.StartSessionAsync("player", ct);

        var sink = new Sink(origin, failOrigin, scenario);
        await using var router = new ClientNotificationCommandRouter(sink,
            TestNotificationProfiles.JsonCommands());
        var states = new GameHandshakeConnectionStateRegistry();
        using var slots = new SemaphoreSlim(0, 1);
        await using var lease = states.RegisterPending(Connection, TimeSpan.FromSeconds(30), slots, NullLogger.Instance);
        Assert.True(states.MarkComplete(Connection));
        var handled = Signal();
        var requests = new RpcServiceRegistry();
        requests.RegisterRaw(1, 1, async (_, _, _, token) =>
        {
            try
            {
                // Actor workers receive the publication scope explicitly, without the caller's execution context.
                var publications = RpcResponsePublicationScope.Capture();
                Task work;
                using (ExecutionContext.SuppressFlow())
                    work = Task.Run(() =>
                    {
                        using var attached = RpcResponsePublicationScope.Attach(publications);
                        Publish(peer);
                    }, token);
                await work;
                await sink.PeerEntered.Task.WaitAsync(token);
                if (login) await game.BindSessionAsync(origin, Connection, token);
                if (scenario == "other-login") await game.BindSessionAsync(origin, "other", token);
                if (bound || login) Publish(origin);
                switch (scenario)
                {
                    case "pending":
                        await sessions.PrepareProfiledSessionBindingAsync(origin, "next", "json", token);
                        break;
                    case "replacement":
                    case "slow":
                    case "cancel":
                        await sessions.PrepareProfiledSessionBindingAsync(origin, "next", "json", token);
                        await sessions.CommitSessionBindingAsync(origin, "next", token);
                        break;
                    case "disconnect":
                    case "login-disconnect":
                        await sessions.MarkConnectionDisconnectedAsync(Connection, token);
                        break;
                }
                handled.TrySetResult();
                return RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty);
            }
            catch (Exception ex) { handled.TrySetException(ex); throw; }
        });

        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var json = new JsonRpcSerializer();
        await using var server = new RpcSession(serverTransport, json, requests, Connection, true,
            requestGates: scenario == "internal" ? [] : [new GameHandshakeRpcGate(states, sessions)]);
        await using var client = new RpcClientRuntime(clientTransport, json);
        await server.StartAsync(ct);
        await client.StartAsync(ct);
        try
        {
            var call = client.CallAsync(new RpcMethod<int, RpcVoid>(1, 1), 0, ct).AsTask();
            await handled.Task.WaitAsync(ct);
            if (expectError)
                Assert.Equal(RpcStatus.InternalError, (await Assert.ThrowsAsync<RpcException>(() => call)).Status);
            else
                await call.WaitAsync(ct);
            if (scenario == "pending")
            {
                await sessions.RollbackSessionBindingAsync(origin, "next", ct);
                Assert.Equal(origin, await sessions.GetCurrentSessionAsync(Connection, ct));
            }
            if (scenario == "slow") Assert.False(sink.Release.Task.IsCompleted);
        }
        finally { sink.Release.TrySetResult(); }
        await router.WaitForIdleAsync(peer, ct);
        await router.WaitForIdleAsync(origin, ct);
        Assert.Equal(1, sink.PeerWrites);
        Assert.Equal(bound || login ? 1 : 0, sink.OriginWrites);

        void Publish(GameSessionKey key) =>
            Assert.Equal(ClientNotificationStatus.Accepted, router.Enqueue(new ClientNotificationCommand
            {
                OwnerKey = key.OwnerKey, SessionId = key.SessionId, CallbackContractType = "test", MethodName = "notify"
            }));
    }

    private sealed class Sink(GameSessionKey origin, bool failOrigin, string scenario) : IReliablePushRuntime
    {
        public TaskCompletionSource PeerEntered { get; } = Signal();
        public TaskCompletionSource Release { get; } = Signal();
        public int PeerWrites;
        public int OriginWrites;

        public async ValueTask<ClientNotificationStatus> PublishAsync(GameSessionKey session,
            ClientNotificationCommand command, CancellationToken cancellationToken = default)
        {
            if (session == origin)
            {
                Interlocked.Increment(ref OriginWrites);
                return failOrigin ? ClientNotificationStatus.Failed : ClientNotificationStatus.Accepted;
            }
            Interlocked.Increment(ref PeerWrites);
            PeerEntered.TrySetResult();
            if (scenario == "slow") await Release.Task.WaitAsync(cancellationToken);
            if (scenario == "cancel") throw new OperationCanceledException();
            return failOrigin ? ClientNotificationStatus.Accepted : ClientNotificationStatus.CallbackUnavailable;
        }

        public ValueTask<ClientNotificationStatus> PublishGeneratedAsync<TCallback, TPayload>(
            GameSessionKey session, int serviceId, int methodId, string methodName, TPayload payload,
            CancellationToken cancellationToken = default) where TCallback : class => throw new NotSupportedException();

        public ValueTask<bool> TryReplayAsync(GameSessionKey session, string connectionId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
