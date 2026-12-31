using System.Collections.Concurrent;
using System.Diagnostics;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Tests.Actors;
using Lakona.Game.Server.Tests.Testing;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Tcp;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class HotfixActorClusterHandlerTests
{
    private const string PeerVariable = "LAKONA_TEST_ACTOR_RETRY_PEER";
    private static readonly string[] Cases = ["ok", "stale", "business", "missing", "explicit", "once", "same", "void"];

    [Fact]
    public async Task An_accepted_dispatcher_cannot_report_nested_rejection_as_its_own()
    {
        var runtime = new RecordingActorRuntime();
        runtime.Actor.OnTurn = _ => throw ActorNotFoundException.BeforeDispatch(
            ActorId.From("user/1"), "test", "Nested", "different call on the same actor");
        var descriptor = CreatePingDescriptor();
        await using var fixture = CreateFixture(runtime, CreateSnapshot(descriptor));
        var invocation = CreateInvocation<PingRequest, PingReply>(descriptor.MethodId, new PingRequest());
        using var response = await InvokeAsync(fixture.Handler, invocation, false, TestContext.Current.CancellationToken);
        var reply = ClusterActorWireCodec.DecodeReply(response.Memory);
        Assert.Equal(RemoteActorStatus.RouteNotFound, reply.Status);
        Assert.Equal(RemoteActorRetrySafety.Indeterminate, reply.RetrySafety);
    }

    [Fact]
    public async Task Retry_evidence_is_local_to_one_actor_call_over_TCP()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        if (Environment.GetEnvironmentVariable(PeerVariable) is { } peer)
        {
            var parts = peer.Split(',');
            Assert.NotEqual(Environment.ProcessId, int.Parse(parts[0]));
            await RunRetryClientAsync(int.Parse(parts[1]), new ActorActivationId(Guid.Parse(parts[2])), ct);
            return;
        }

        var actorId = ActorId.From("user/1");
        var location = CreateLocation();
        var identity = new LocalActorNodeIdentity(location.NodeReference.Node);
        identity.Observe(location.NodeReference);
        var gate = new DistributedWorkAdmissionGate();
        gate.Open();
        var snapshot = CreateSnapshot(CreatePingDescriptor(), additional: CreateNotifyDescriptor());
        await using var services = new ServiceCollection()
            .AddSingleton(identity)
            .AddLakonaGameServerActors()
            .AddSingleton<IActorDirectory, TestActorDirectory>()
            .AddSingleton<IActorDirectoryCache, InMemoryActorDirectoryCache>()
            .AddSingleton<IDistributedWorkAdmissionGate>(gate)
            .AddSingleton<IHotfixRuntimeAccessor>(new FixedRuntimeAccessor(snapshot))
            .BuildServiceProvider();
        var catalog = services.GetRequiredService<ActorActivationCatalog>();
        await catalog.CreateAsync<TestActor>(actorId, ct);
        var record = await services.GetRequiredService<IActorDirectory>().ResolveAsync(actorId, ct);
        Assert.NotNull(record);
        var turns = new ConcurrentDictionary<string, int>();
        await catalog.TellAsync<TestActor>(actorId, (actor, _) =>
        {
            actor.OnTurn = async key =>
            {
                var visits = turns.AddOrUpdate(key, 1, (_, previous) => previous + 1);
                if (key is "ok" or "stale" || key == "once" && visits > 1) return;
                if (key == "business")
                    throw new ActorNotFoundException(actorId, "test", "nested", "business failure");
                if (key == "same")
                {
                    await ((IActorActivationDispatcher)catalog).AskExactAsync(typeof(TestActor), actorId,
                        ActorActivationId.New(), static (_, _) => default, ct);
                    return;
                }

                await catalog.AskAsync<TestActor, string>(ActorId.From("user/missing"), static (_, _) => default, ct);
            };
            return default;
        }, ct);

        await using var listener = new TcpConnectionAcceptor(0);
        var endpoint = new NodeEndpoint(listener.ListenAddress);
        var received = new ConcurrentDictionary<string, int>();
        var bound = new RpcServiceRegistry();
        ClusterActorRpcBinder.Bind(bound, new HotfixActorClusterHandler(catalog, identity, MembershipFor(endpoint), services));
        Assert.True(bound.TryGetHandler(ClusterProtocol.ServiceId, ClusterProtocol.Methods.ActorAsk, out var ask));
        var registry = new RpcServiceRegistry();
        // Count the actual inbound requests before the handler can reject a stale activation.
        registry.Register(ClusterProtocol.ServiceId, ClusterProtocol.Methods.ActorAsk, (session, frame, token) =>
        {
            var wire = ClusterActorWireCodec.DecodeRequest(frame.Payload.Memory);
            Assert.True(snapshot.DispatchTable!.TryResolveActorMethod(wire.Header.MethodId, out var descriptor));
            var key = descriptor.Codec.DeserializeRequest(wire.Body) switch
            {
                PingRequest ping => ping.Value,
                NotifyRequest notify => notify.Value,
                _ => throw new InvalidOperationException("Unexpected Actor request.")
            };
            received.AddOrUpdate(key, 1, static (_, count) => count + 1);
            return ask(session, frame, token);
        });

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { typeof(HotfixActorClusterHandlerTests).Assembly.Location, "-method",
                $"{typeof(HotfixActorClusterHandlerTests).FullName}.{nameof(Retry_evidence_is_local_to_one_actor_call_over_TCP)}" }
        };
        start.Environment[PeerVariable] = $"{Environment.ProcessId},{new Uri(listener.ListenAddress).Port},{record.ActivationId.Value}";
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync(ct);
        var error = child.StandardError.ReadToEndAsync(ct);
        try
        {
            var accept = listener.AcceptAsync(ct).AsTask();
            var exit = child.WaitForExitAsync(ct);
            if (await Task.WhenAny(accept, exit) == exit)
                Assert.Fail(await output + await error);

            await using var socket = (await accept).Transport;
            await ClusterRpcProtocolNegotiation.NegotiateServerAsync(socket, ClusterProtocol.Identifier, ct);
            await using var session = TestRpcSession.Create(socket, new ClusterRpcChannel().Serializer, false, registry);
            await session.StartAsync(ct);
            await exit;
            Assert.True(child.ExitCode == 0, await output + await error);
            Assert.True(await gate.CloseAndDrainAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(Cases.Order(), received.Keys.Order());
            Assert.Equal(Cases.Order(), turns.Keys.Order());
            Assert.All(Cases, key =>
            {
                Assert.Equal(key == "stale" ? 2 : 1, received[key]);
                Assert.Equal(1, turns[key]);
            });
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
            await snapshot.RetireAsync();
        }
    }

    private static async Task RunRetryClientAsync(int port, ActorActivationId activation, CancellationToken ct)
    {
        var channel = new ClusterRpcChannel();
        var endpoint = new NodeEndpoint($"tcp://127.0.0.1:{port}");
        await using var socket = await channel.ConnectAsync(endpoint, ct);
        await using var client = new RpcClientRuntime(socket, channel.Serializer);
        await client.StartAsync(ct);
        var factory = new FixedClientFactory(client);
        var target = CreateLocation().NodeReference;
        var actorId = ActorId.From("user/1");
        var directory = new TestActorDirectory();
        await directory.AcquireAsync(actorId, target, activation, ct);
        var cache = new InMemoryActorDirectoryCache();
        var invoker = new RemoteActorInvoker(new RpcClusterActorTransport(factory, MembershipFor(endpoint)), directory, cache);
        var observations = new List<(string Case, RemoteActorInvocationResult Result)>();
        foreach (var key in Cases)
        {
            if (key == "stale")
                cache.Set(new ActorDirectoryRecord(actorId, target, ActorActivationId.New(), DateTimeOffset.UtcNow));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            var invocation = key == "void"
                ? RemoteActorInvocation.Create(target.Node, actorId, "test", "Notify", CreateNotifyDescriptor().MethodId,
                    new NotifyRequest { Value = key }, deadline)
                : RemoteActorInvocation.Create<PingRequest, PingReply>(target.Node, actorId, "test", "Ping",
                    CreatePingDescriptor().MethodId, new PingRequest { Value = key }, deadline,
                    ownerReference: key == "explicit" ? target : null, activationId: key == "explicit" ? activation : null);
            var result = await invoker.AskAsync(invocation, ct);
            observations.Add((key, result));
        }

        Assert.All(observations, record =>
        {
            Assert.Equal(record.Case is "ok" or "stale" ? RemoteActorStatus.Replied : RemoteActorStatus.RouteNotFound, record.Result.Status);
            Assert.Equal(RemoteActorRetrySafety.Indeterminate, record.Result.RetrySafety);
        });
    }

    private static IClusterMembership MembershipFor(NodeEndpoint endpoint)
    {
        var location = CreateLocation();
        return new ImmediateTestClusterMembership(new ClusterMembershipSnapshot(
            location.NodeReference.Cluster, location.MembershipView,
            [new ClusterMember(location.NodeReference, ClusterMemberState.Active, endpoint)]));
    }

}
