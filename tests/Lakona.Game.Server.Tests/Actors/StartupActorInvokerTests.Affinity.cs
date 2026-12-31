using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Tests.Testing;
using Lakona.Rpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class StartupActorInvokerTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("lost-reply")]
    [InlineData("empty")]
    [InlineData("generation")]
    [InlineData("pending")]
    [InlineData("wrong-target")]
    [InlineData("not-applied")]
    public async Task Pending_requires_exact_retention_before_dispatch_and_survives_owner_loss(string fault)
    {
        var network = await AffinityNetwork.StartAsync();
        network.Fault = fault;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(network.PostAsync);
            Assert.Empty(network.Deliveries);
            var pending = await network.LookupAsync();
            Assert.True(pending.Pending);
            Assert.Equal(1, pending.Generation);
            Assert.Equal(network.A, pending.Target);
        }

        network.Fault = null;
        network.Preferred = network.B;
        await network.PostAsync();
        Assert.Equal(3, network.Retains);
        var confirmed = await network.LookupAsync();
        Assert.False(confirmed.Pending);
        Assert.Equal(1, confirmed.Generation);
        Assert.Equal(network.A, confirmed.Target);

        network.Publish(network.A, network.B);
        await network.PostAsync();
        Assert.Equal(confirmed, await network.LookupAsync());
        Assert.Equal([network.A, network.A], network.Deliveries);
        Assert.Equal(1, network.Selections);
    }

    [Fact]
    public async Task Concurrent_initial_requests_can_only_finish_the_same_reservation()
    {
        var network = await AffinityNetwork.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        network.AfterRetain = async () =>
        {
            network.AfterRetain = null;
            entered.TrySetResult();
            await resume.Task.WaitAsync(TestContext.Current.CancellationToken);
        };
        var first = network.PostAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            network.Preferred = network.B;
            await network.PostAsync();
            Assert.Equal(2, network.Retains);
            Assert.False((await network.LookupAsync()).Pending);
        }
        finally
        {
            resume.TrySetResult();
        }
        await first;
        Assert.Equal([network.A, network.A], network.Deliveries);
        Assert.Equal(1, network.Selections);
        Assert.Equal(1, (await network.LookupAsync()).Generation);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("lost-reply")]
    public async Task Shard_recovery_honors_only_the_actual_replica_commit(string fault)
    {
        var network = await AffinityNetwork.StartAsync();
        network.Fault = fault;
        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(network.PostAsync);
        Assert.Empty(network.Deliveries);
        network.Fault = null;
        network.Preferred = network.B;
        network.Publish(network.A, network.B);
        await network.PostAsync();
        var target = fault == "before" ? network.B : network.A;
        Assert.Equal([target], network.Deliveries);
        var confirmed = await network.LookupAsync();
        Assert.False(confirmed.Pending);
        Assert.Equal(target, confirmed.Target);
    }

    [Fact]
    public async Task A_late_retain_cannot_overwrite_a_replacement_generation()
    {
        var network = await AffinityNetwork.StartAsync();
        var retained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        network.AfterRetain = async () =>
        {
            network.AfterRetain = null;
            retained.TrySetResult();
            await release.Task.WaitAsync(TestContext.Current.CancellationToken);
        };
        var old = network.PostAsync();
        try
        {
            await retained.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True((await network.LookupAsync()).Pending);
            network.Publish(network.B, network.Owner);
            network.Preferred = network.B;
            await network.PostAsync();
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(() => old);
        var current = await network.LookupAsync();
        Assert.Equal(2, current.Generation);
        Assert.False(current.Pending);
        Assert.Equal(network.B, current.Target);
        Assert.Equal([network.B], network.Deliveries);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_live_owner_keeps_its_key_through_capability_withdrawal_and_rollback(
        bool incompatible, bool pending)
    {
        var network = await AffinityNetwork.StartAsync();
        if (pending)
        {
            network.Fault = "before";
            await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(network.PostAsync);
            network.Fault = null;
        }
        else
        {
            await network.PostAsync();
        }
        var original = await network.LookupAsync();
        network.Preferred = network.B;
        network.WithdrawA(incompatible);
        await Assert.ThrowsAsync<StartupActorUnavailableException>(network.PostAsync);
        await Assert.ThrowsAsync<StartupActorUnavailableException>(network.TryBindBAsync);
        Assert.Equal(original, await network.LookupAsync());
        Assert.Equal(1, network.Selections);
        Assert.Equal(1, network.Retains);

        network.Publish(network.A, network.B, network.Owner);
        await network.PostAsync();
        Assert.Equal(original with { Pending = false }, await network.LookupAsync());
        Assert.Equal(pending ? [network.A] : new[] { network.A, network.A }, network.Deliveries);
        Assert.Equal(1, network.Selections);

        network.Publish(network.B, network.Owner);
        await network.PostAsync();
        Assert.Equal(network.B, network.Deliveries.Last());
        Assert.Equal(2, (await network.LookupAsync()).Generation);
        Assert.Equal(2, network.Selections);
    }

    [Fact]
    public async Task Withdrawal_during_retention_cannot_authorize_dispatch()
    {
        var network = await AffinityNetwork.StartAsync();
        network.AfterRetain = () =>
        {
            network.AfterRetain = null;
            network.WithdrawA(incompatible: false);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<StartupActorUnavailableException>(network.PostAsync);
        Assert.Empty(network.Deliveries);
        Assert.Equal(network.A, (await network.LookupAsync()).Target);
        network.Publish(network.A, network.B, network.Owner);
        await network.PostAsync();
        Assert.Equal([network.A], network.Deliveries);
    }

    [Fact]
    public async Task A_request_cannot_recreate_a_destroyed_replica_claim_from_a_stale_descriptor()
    {
        var token = TestContext.Current.CancellationToken;
        var member = Member("node-a", 1);
        var identity = new LocalActorNodeIdentity(member.Reference.Node);
        identity.Observe(member.Reference);
        var directory = new TestActorDirectory();
        await using var services = new ServiceCollection()
            .AddSingleton(identity)
            .AddLakonaGameServerActors()
            .AddSingleton<IActorDirectory>(directory)
            .BuildServiceProvider();
        var catalog = services.GetRequiredService<ActorActivationCatalog>();
        var id = StartupActorIdentity.CreateReplicaId("test", identity.NodeId);
        await catalog.EnsureAsync<TestActor>(id, token);
        var initial = Assert.IsType<ActorDirectoryRecord>(await directory.ResolveAsync(id, token));
        var declaration = ActorStartupDeclaration.Create<TestActor, string>(context => context.Candidates.Single());
        var membership = new ImmediateTestClusterMembership(new ClusterMembershipSnapshot(
            member.Reference.Cluster, new MembershipViewId(1), [member]));
        var hotfix = new HotfixRuntimeSnapshot(new NoopHotfixInvoker(), new EmptyServiceProvider(), [declaration], "build-1");
        var affinity = new StartupActorAffinityDirectory(membership, new FixedClusterClientFactory(new RetainFailingRpcClient()), identity);
        var invoker = new StartupActorInvoker(new StubHotfixAccessor(hotfix), new ClusterCapabilityIndex(membership),
            identity, new RecordingRemoteInvoker(), new RemoteActorOptions(),
            affinityDirectory: affinity, actorDirectory: directory, membership: membership);

        var turns = 0;
        Task<int> Call() => invoker.CallAsync<TestActor, string, Request, int>(
            "tenant", "test", "Ping", 1, new Request("call"),
            (actorId, _, ct) => catalog.AskAsync<TestActor, int>(actorId,
                (_, _) => new ValueTask<int>(++turns), ct), token).AsTask();
        Assert.Equal(1, await Call());
        await catalog.DestroyAsync<TestActor>(id, token);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Assert.Null(await directory.ResolveAsync(id, token));
            var failure = await Record.ExceptionAsync(Call);
            Assert.Null(await directory.ResolveAsync(id, token));
            Assert.IsType<StartupActorUnavailableException>(failure);
            Assert.Equal(1, turns);
        }

        await catalog.EnsureAsync<TestActor>(id, token);
        var next = Assert.IsType<ActorDirectoryRecord>(await directory.ResolveAsync(id, token));
        Assert.NotEqual(initial.ActivationId, next.ActivationId);
        Assert.Equal(2, await Call());
    }

    // Three real shard participants. Only the transport is replaced, so the
    // test can fail either side of the replica's retention commit.
    private sealed class AffinityNetwork : IClusterClientFactory
    {
        private readonly Dictionary<NodeReference, StartupActorAffinityDirectory> directories = [];
        private readonly TestActorDirectory replicas = new();
        private readonly RecordingRemoteInvoker remote = new();
        private readonly ImmediateTestClusterMembership membership;
        private readonly StartupActorInvoker invoker;
        private readonly string key;
        private readonly ActorId id;
        private readonly CancellationToken token = TestContext.Current.CancellationToken;
        public NodeReference A { get; }
        public NodeReference B { get; }
        public NodeReference Owner { get; }
        public NodeReference Preferred { get; set; }
        public int Selections { get; private set; }
        public int Retains { get; private set; }
        public string? Fault { get; set; }
        public Func<Task>? AfterRetain { get; set; }
        public IEnumerable<NodeReference?> Deliveries => remote.Invocations.Select(value => value.OwnerReference);

        private AffinityNetwork()
        {
            var cluster = new ClusterIncarnationId(Guid.Parse("58600000-0000-0000-0000-000000000000"));
            A = AffinityReference(cluster, "node-a", 1);
            B = AffinityReference(cluster, "node-b", 2);
            Owner = AffinityReference(cluster, "node-c", 3);
            Preferred = A;
            var initial = View(1, A, B, Owner);
            membership = new ImmediateTestClusterMembership(initial);
            foreach (var member in initial.Members)
            {
                var local = new LocalActorNodeIdentity(member.Reference.Node);
                local.Observe(member.Reference);
                directories.Add(member.Reference, new StartupActorAffinityDirectory(membership, this, local));
            }
            key = Enumerable.Range(0, 10_000).Select(index => $"tenant-{index}").First(candidate =>
            {
                var shard = StartupActorAffinityLayout.GetShard(StartupActorIdentity.CreateAffinityId("test", Policy(), candidate));
                return StartupActorAffinityLayout.GetOwner(shard, initial) == Owner
                    && StartupActorAffinityLayout.GetOwner(shard, View(2, A, B)) == B;
            });
            id = StartupActorIdentity.CreateAffinityId("test", Policy(), key);
            var declaration = ActorStartupDeclaration.Create<TestActor, string>(context =>
            {
                Selections++;
                return context.Candidates.Single(candidate => candidate.NodeId == Preferred.Node.Value);
            });
            var hotfix = new HotfixRuntimeSnapshot(new NoopHotfixInvoker(), new EmptyServiceProvider(), [declaration], "build-1");
            invoker = new StartupActorInvoker(
                new StubHotfixAccessor(hotfix), new ClusterCapabilityIndex(membership),
                new LocalActorNodeIdentity("producer"), remote, new RemoteActorOptions(),
                affinityDirectory: directories[B], actorDirectory: replicas, membership: membership);
        }

        public static async Task<AffinityNetwork> StartAsync()
        {
            var network = new AffinityNetwork();
            foreach (var target in new[] { network.A, network.B })
                await network.replicas.AcquireAsync(StartupActorIdentity.CreateReplicaId("test", target.Node),
                    target, ActorActivationId.New(), network.token);
            return network;
        }

        private ClusterMembershipSnapshot View(long version, params NodeReference[] nodes) =>
            new(A.Cluster, new MembershipViewId(version), nodes.Select(node =>
                node == Owner ? new ClusterMember(node, ClusterMemberState.Active, new NodeEndpoint("tcp://node-c:21000"))
                    : AffinityMember(node, ClusterMemberState.Active)).ToArray());

        public void Publish(params NodeReference[] nodes) =>
            membership.Current = View(membership.Current.View.Value + 1, nodes);

        public void WithdrawA(bool incompatible)
        {
            var members = membership.Current.Members.Select(m => m.Reference == A
                ? new ClusterMember(A, m.State, m.ClusterEndpoint, m.Labels, [],
                    incompatible ? [new StartupActorDescriptor("test", "other-policy", "build-2")] : [])
                : m).ToArray();
            membership.Current = new ClusterMembershipSnapshot(A.Cluster, new MembershipViewId(membership.Current.View.Value + 1), members);
        }

        public Task TryBindBAsync() =>
            directories[B].BindAsync(id, B, "test", Policy(), token).AsTask();

        public async Task<StartupActorAffinityRecord> LookupAsync() =>
            Assert.IsType<StartupActorAffinityRecord>(await directories[B].LookupAsync(id, token));

        public Task PostAsync() => invoker.PostAsync<TestActor, string, Request>(
            key, "test", "Ping", 1, new("hello"), static (_, _, _) => throw new InvalidOperationException(), token).AsTask();

        public ValueTask<IRpcClient> GetClientAsync(RouteLocation target, CancellationToken cancellationToken = default) =>
            new(new Client(this, directories[target.NodeReference]));

        private sealed class Client(AffinityNetwork network, StartupActorAffinityDirectory directory) : IRpcClient
        {
            public async ValueTask<TResult> CallAsync<TArg, TResult>(
                RpcMethod<TArg, TResult> method, TArg? arg, CancellationToken ct = default)
            {
                var retain = method.MethodId == ClusterProtocol.Methods.StartupAffinityRetain;
                if (retain)
                {
                    network.Retains++;
                    if (network.Fault == "before") throw new ActorDirectoryUnavailableException("No delivery.");
                }
                var reply = await directory.HandleAsync((RpcMethod<AffinityRequest, AffinityReply>)(object)method,
                    Assert.IsType<AffinityRequest>(arg), ct);
                if (retain)
                {
                    if (network.AfterRetain is { } callback) await callback();
                    switch (network.Fault)
                    {
                        case "lost-reply": throw new ActorDirectoryUnavailableException("No reply.");
                        case "empty": reply = new AffinityReply(); break;
                        case "generation": reply.Generation++; break;
                        case "pending": reply.Pending = true; break;
                        case "wrong-target": reply.Incarnation = network.B.Incarnation.Value; break;
                        case "not-applied": reply.Applied = false; break;
                    }
                }
                return (TResult)(object)reply;
            }

            public void RegisterNotificationHandler<TArg>(RpcNotificationMethod<TArg> method, Func<TArg, ValueTask> handler) =>
                throw new NotSupportedException();
        }
    }
}
