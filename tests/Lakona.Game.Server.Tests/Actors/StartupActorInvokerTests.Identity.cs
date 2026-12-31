using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Tests.Testing;
using Lakona.Rpc.Core;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class StartupActorInvokerTests
{
    [Theory]
    [InlineData("ask", false)]
    [InlineData("call", false)]
    [InlineData("post", false)]
    [InlineData("ask", true)]
    [InlineData("call", true)]
    [InlineData("post", true)]
    public async Task Same_name_target_requires_the_observed_process_before_dispatch(string path, bool observed)
    {
        var token = TestContext.Current.CancellationToken;
        var cluster = new ClusterIncarnationId(Guid.NewGuid());
        var view = CreateMembership(cluster, 1, "node-a");
        var membership = new ImmediateTestClusterMembership(view);
        var identity = new LocalActorNodeIdentity("node-a");
        if (observed) identity.Observe(AffinityReference(cluster, "node-a", 2));
        var declaration = ActorStartupDeclaration.Create<TestActor, string>(static c => c.Candidates[0]);
        var hotfix = new HotfixRuntimeSnapshot(new NoopHotfixInvoker(), new EmptyServiceProvider(), [declaration], "build-1");
        var remote = new RecordingRemoteInvoker();
        var invoker = new StartupActorInvoker(
            new StubHotfixAccessor(hotfix), new ClusterCapabilityIndex(membership),
            identity, remote, new RemoteActorOptions(), affinityDirectory: new TestAffinityDirectory(),
            actorDirectory: await RegisterReplicasAsync(view), membership: membership);
        var calls = 0;
        Task Invoke() => path switch
        {
            "ask" => invoker.CallAsync<TestActor, string, Request, int>("key", "test", "Ping", 1,
                new("request"), (_, _, _) => new(++calls), token).AsTask(),
            "call" => invoker.CallAsync<TestActor, string, Request>("key", "test", "Ping", 1,
                new("request"), (_, _, _) => { calls++; return default; }, token).AsTask(),
            _ => invoker.PostAsync<TestActor, string, Request>("key", "test", "Ping", 1,
                new("request"), (_, _, _) => { calls++; return new(ActorTellResult.Accepted); }, token).AsTask()
        };

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(Invoke);
        Assert.Equal(0, calls);
        Assert.Empty(remote.Invocations);
        if (!observed)
        {
            identity.Observe(Assert.Single(view.Members).Reference);
            await Invoke();
            Assert.Equal(1, calls);
            Assert.Empty(remote.Invocations);
        }
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("retain")]
    [InlineData("snapshot")]
    public async Task Same_name_target_cannot_impersonate_an_affinity_participant(string path)
    {
        var token = TestContext.Current.CancellationToken;
        var cluster = new ClusterIncarnationId(Guid.NewGuid());
        var view = CreateMembership(cluster, 1, "node-a");
        var target = Assert.Single(view.Members).Reference;
        var identity = new LocalActorNodeIdentity(target.Node);
        identity.Observe(AffinityReference(cluster, "node-a", 2));
        var directory = new StartupActorAffinityDirectory(new ImmediateTestClusterMembership(view),
            new FixedClusterClientFactory(new RetainFailingRpcClient()), identity);
        var id = FindAffinityIdOwnedBy(view, target);
        if (path == "owner")
        {
            await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(() => directory.LookupAsync(id, token).AsTask());
            return;
        }

        var request = new AffinityRequest
        {
            Id = id.Value, Cluster = cluster.Value, Incarnation = target.Incarnation.Value,
            Node = target.Node.Value, Generation = 1, View = view.View.Value,
            AuthorityCluster = cluster.Value, AuthorityIncarnation = target.Incarnation.Value,
            AuthorityNode = target.Node.Value
        };
        var method = new RpcMethod<AffinityRequest, AffinityReply>(ClusterProtocol.ServiceId,
            path == "retain" ? ClusterProtocol.Methods.StartupAffinityRetain : ClusterProtocol.Methods.StartupAffinityOwnerSnapshot,
            "StartupAffinity", path);
        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(
            () => directory.HandleAsync(method, request, token).AsTask());
    }
}
