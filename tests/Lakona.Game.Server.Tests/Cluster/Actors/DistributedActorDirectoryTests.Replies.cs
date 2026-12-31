using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Cluster.Actors;

public sealed partial class DistributedActorDirectoryTests
{
    [Theory]
    [InlineData("lookup", "unavailable")]
    [InlineData("lookup", "unknown")]
    [InlineData("lookup", "conflict")]
    [InlineData("lookup", "stale")]
    [InlineData("lookup", "actor")]
    [InlineData("lookup", "cluster")]
    [InlineData("lookup", "host")]
    [InlineData("lookup", "incarnation")]
    [InlineData("lookup", "empty-activation")]
    [InlineData("lookup", "redirect-with-claim")]
    [InlineData("acquire", "activation")]
    [InlineData("acquire", "another-owner")]
    [InlineData("acquire", "unavailable")]
    [InlineData("acquire", "missing-conflict")]
    [InlineData("release", "unavailable")]
    [InlineData("release", "missing-conflict")]
    [InlineData("release", "same-conflict")]
    [InlineData("release", "success-with-claim")]
    public async Task Operation_rejects_inconsistent_directory_evidence(string operation, string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new ReplyFixture();
        var actor = fixture.Actor;
        var host = fixture.Caller;
        var id = ActorActivationId.New();
        if (operation != "acquire")
            Assert.True((await fixture.Directory.AcquireAsync(actor, host, id, ct)).Acquired);
        fixture.Network.EditReply = reply =>
        {
            var claim = reply.Record ?? new ActorDirectoryRecordDto
            {
                ActorId = actor.Value, HostCluster = host.Cluster.Value, HostNode = host.Node.Value,
                HostIncarnation = host.Incarnation.Value, Activation = id.Value
            };
            reply.Record = claim;
            switch (fault)
            {
                case "unavailable":
                    reply.Status = (int)ActorDirectoryOperationStatus.Unavailable;
                    if (operation == "lookup") reply.Record = null;
                    break;
                case "unknown": reply.Status = 789; reply.Record = null; break;
                case "conflict":
                case "same-conflict": reply.Status = (int)ActorDirectoryOperationStatus.ConditionFailed; break;
                case "missing-conflict":
                    reply.Status = (int)ActorDirectoryOperationStatus.ConditionFailed;
                    reply.Record = null;
                    break;
                case "stale": reply.View--; reply.Record = null; break;
                case "actor": claim.ActorId = "someone-else"; break;
                case "cluster": claim.HostCluster = Guid.NewGuid(); break;
                case "host": claim.HostNode = " "; break;
                case "incarnation": claim.HostIncarnation = Guid.NewGuid(); break;
                case "empty-activation": claim.Activation = Guid.Empty; break;
                case "activation": claim.Activation = Guid.NewGuid(); break;
                case "another-owner":
                    claim.HostNode = fixture.Remote.Node.Value;
                    claim.HostIncarnation = fixture.Remote.Incarnation.Value;
                    break;
                case "redirect-with-claim":
                    reply.Status = (int)ActorDirectoryOperationStatus.RefreshRequired;
                    fixture.Network.EditReply = null;
                    break;
                case "success-with-claim": break;
                default: throw new ArgumentOutOfRangeException(nameof(fault));
            }
        };

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(async () =>
        {
            switch (operation)
            {
                case "lookup": await fixture.Directory.ResolveAsync(actor, ct); break;
                case "acquire": await fixture.Directory.AcquireAsync(actor, host, id, ct); break;
                case "release": await fixture.Directory.ReleaseClaimAsync(actor, host, id, ct); break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
        });
    }

    [Fact]
    public async Task Destroy_requires_confirmed_absence_and_can_retry_after_a_redirect()
    {
        using var fixture = new ReplyFixture();
        using var services = new ServiceCollection().BuildServiceProvider();
        var host = fixture.Caller;
        var handler = new ActorLifecycleRpcHandler(null!, fixture.Directory, null!,
            TestLocalIdentity.Observed(host), services);
        var request = new ActorLifecycleDestroyRequest
        {
            Actor = "room",
            Target = new ActorLifecycleWireTarget
            {
                ActorId = fixture.Actor.Value, ClusterIncarnation = host.Cluster.Value,
                Node = host.Node.Value, NodeIncarnation = host.Incarnation.Value, ActivationId = Guid.NewGuid()
            }
        };
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        fixture.Network.EditReply = reply =>
        {
            if (++calls == 1) reply.Status = (int)ActorDirectoryOperationStatus.Unavailable;
            else if (calls == 2) reply.Status = (int)ActorDirectoryOperationStatus.RefreshRequired;
        };

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(() => handler.HandleDestroyAsync(request, ct).AsTask());
        Assert.True((await handler.HandleDestroyAsync(request, ct)).Succeeded);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Uninitialized_reply_cannot_confirm_absence()
    {
        var local = Reference("local", 1);
        var snapshot = Snapshot(1, Active(local));
        var reply = new ActorDirectoryReply { View = snapshot.View.Value };
        Assert.Throws<ActorDirectoryUnavailableException>(() => ActorDirectoryWire.DecodeReply(
            ActorDirectoryProtocol.Lookup.MethodId, reply, snapshot, ActorId.From("room"), null, null));
    }

    [Fact]
    public async Task Activation_only_request_cannot_delete_a_claim_even_if_it_bypasses_protocol_negotiation()
    {
        var local = Reference("local", 1);
        var snapshot = Snapshot(1, Active(local));
        using var directory = Directory(local, new MutableMembership(snapshot), new DirectoryNetwork(), snapshot);
        var actor = ActorId.From("room");
        var id = ActorActivationId.New();
        var ct = TestContext.Current.CancellationToken;
        Assert.True((await directory.AcquireAsync(actor, local, id, ct)).Acquired);
        var request = new ActorDirectoryRequest
        {
            ActorId = actor.Value, Activation = id.Value, View = snapshot.View.Value,
            PartitionIndex = new ActorDirectoryRing(snapshot).GetOwner(actor).Index
        };

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(() =>
            directory.HandleAsync(ActorDirectoryProtocol.Release, request, ct).AsTask());
        Assert.Equal(id, (await directory.ResolveAsync(actor, ct))!.ActivationId);
    }

    [Fact]
    public async Task Empty_activation_is_rejected_before_it_can_create_a_claim()
    {
        using var fixture = new ReplyFixture();
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Directory.AcquireAsync(fixture.Actor, fixture.Caller, default, ct).AsTask());
        Assert.Null(await fixture.Directory.ResolveAsync(fixture.Actor, ct));
    }

    private sealed class ReplyFixture : IDisposable
    {
        public NodeReference Caller { get; } = Reference("caller", 1);
        public NodeReference Remote { get; } = Reference("remote", 2);
        public DirectoryNetwork Network { get; } = new();
        public DistributedActorDirectory Directory { get; }
        public ActorId Actor { get; }
        private readonly DistributedActorDirectory remote;

        public ReplyFixture()
        {
            var snapshot = Snapshot(4, Active(Caller), Active(Remote));
            Actor = FindActorOwnedBy(Remote, snapshot);
            Directory = DistributedActorDirectoryTests.Directory(Caller, new MutableMembership(snapshot), Network, snapshot);
            remote = DistributedActorDirectoryTests.Directory(Remote, new MutableMembership(snapshot), Network, snapshot);
            Network.Register(Caller, Directory);
            Network.Register(Remote, remote);
        }

        public void Dispose()
        {
            Directory.Dispose();
            remote.Dispose();
        }
    }
}
