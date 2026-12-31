using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Xunit;

namespace Lakona.Game.Server.Tests.Cluster.Actors;

public sealed partial class DistributedActorDirectoryTests
{
    [Fact]
    public async Task Duplicate_catalog_row_keeps_the_range_locked_until_a_fresh_snapshot_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = Reference("node-a", 1);
        var b = Reference("node-b", 2);
        var before = Snapshot(4, Active(a), Joining(b));
        var after = Snapshot(6, Active(a), Active(b));
        var actors = FindMovedActorsInOnePartitionPair(b, before, after, 2)
            .OrderBy(actor => actor.Value, StringComparer.Ordinal).ToArray();
        var catalog = new TestActorActivationSnapshotSource();
        foreach (var actor in actors)
            catalog.Set(new ActorDirectoryRecord(actor, a, ActorActivationId.New(), DateTimeOffset.UnixEpoch));
        var target = actors[1];
        var network = new DirectoryNetwork { ActivationSnapshotTargetActor = target };
        var membershipA = new MutableMembership(before);
        var membershipB = new MutableMembership(before);
        using var source = Directory(a, membershipA, network, after, catalog);
        using var receiver = Directory(b, membershipB, network, after);
        network.Register(a, source);
        network.Register(b, receiver);
        await source.EnsureViewAsync(before.View, ct);
        await receiver.EnsureViewAsync(before.View, ct);
        await Task.WhenAll(PartitionWorkers(source).Concat(PartitionWorkers(receiver))).WaitAsync(ct);

        var edited = 0;
        network.EditActivationPage = (_, reply) =>
        {
            if (reply.Records.Count != 2 || Interlocked.Exchange(ref edited, 1) != 0) return;
            reply.Records = [reply.Records[0], reply.Records[0]];
            network.PauseActivationSnapshotResponses();
        };

        try
        {
            membershipA.Current = membershipB.Current = after;
            var lookup = receiver.ResolveAsync(target, ct).AsTask();
            await network.WaitForActivationSnapshotResponseAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            var acquisition = receiver.AcquireAsync(target, b, ActorActivationId.New(), ct).AsTask();
            Assert.False(lookup.IsCompleted);
            Assert.False(acquisition.IsCompleted);

            network.ReleaseActivationSnapshotResponses();
            var current = await lookup.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(a, current!.OwnerReference);
            var contender = await acquisition.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.False(contender.Acquired);
            Assert.Equal(current.ActivationId, contender.Record.ActivationId);
        }
        finally { network.ReleaseActivationSnapshotResponses(); }
    }

    [Theory]
    [InlineData("valid", 0)]
    [InlineData("valid", 256)]
    [InlineData("valid", 257)]
    [InlineData("same-page", 2)]
    [InlineData("cross-page", 257)]
    [InlineData("unordered", 2)]
    [InlineData("outside", 1)]
    [InlineData("other-host", 1)]
    [InlineData("truncated", 257)]
    [InlineData("changed-count", 257)]
    public async Task Catalog_recovery_restarts_inconsistent_snapshots_from_zero(string fault, int count)
    {
        var host = Reference("source", 1);
        var local = Reference("receiver", 2);
        var snapshot = Snapshot(4, Active(host), Active(local));
        var catalog = new TestActorActivationSnapshotSource();
        var records = Enumerable.Range(0, count).Select(index => new ActorDirectoryRecord(
            ActorId.From($"recovery/{index:D4}"), host, ActorActivationId.New(), DateTimeOffset.UnixEpoch)).ToArray();
        foreach (var record in records) catalog.Set(record);
        var outside = ActorId.From("outside");
        var hash = ActorDirectoryRing.Hash(outside);
        var range = ActorDirectoryRange.Create(unchecked(hash + 1), hash);
        Assert.False(range.Contains(outside));
        Assert.All(records, record => Assert.True(range.Contains(record.ActorId)));
        var network = new DirectoryNetwork();
        using var source = Directory(host, new MutableMembership(snapshot), network, snapshot, catalog);
        using var receiver = Directory(local, new MutableMembership(snapshot), network, snapshot);
        network.Register(host, source);
        network.Register(local, receiver);
        var ct = TestContext.Current.CancellationToken;
        await source.EnsureViewAsync(snapshot.View, ct);
        await receiver.EnsureViewAsync(snapshot.View, ct);
        await Task.WhenAll(PartitionWorkers(source).Concat(PartitionWorkers(receiver))).WaitAsync(ct);
        var requests = new List<(Guid Id, int Offset)>();
        ActorDirectoryRecordDto? first = null;
        network.EditActivationPage = (request, reply) =>
        {
            if (request.Range.Start != range.Start || request.Range.End != range.End) return;
            requests.Add((request.SnapshotId, request.Offset));
            if (request.SnapshotId != requests[0].Id || fault == "valid") return;
            if (request.Offset == 0) first = reply.Records[0];
            switch (fault)
            {
                case "same-page": reply.Records = [first!, first!]; break;
                case "cross-page" when request.Offset > 0: reply.Records = [first!]; break;
                case "unordered": reply.Records = reply.Records.Reverse().ToArray(); break;
                case "outside": reply.Records[0].ActorId = outside.Value; break;
                case "other-host":
                    reply.Records[0].HostNode = local.Node.Value;
                    reply.Records[0].HostIncarnation = local.Incarnation.Value;
                    break;
                case "truncated" when request.Offset > 0: reply.Records = []; break;
                case "changed-count" when request.Offset > 0: reply.TotalCount++; break;
            }
        };

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var recovered = await receiver.RecoverRangeAsync(new ActorDirectoryRing(snapshot), range, deadline.Token);

        var attempts = requests.GroupBy(r => r.Id).ToArray();
        Assert.Equal(fault == "valid" ? 1 : 2, attempts.Length);
        foreach (var attempt in attempts)
        {
            Assert.NotEqual(Guid.Empty, attempt.Key);
            Assert.Equal(count > 256 ? new[] { 0, 256 } : [0], attempt.Select(r => r.Offset));
        }
        Assert.Equal(records.Select(r => (r.ActorId, r.OwnerReference, r.ActivationId)),
            recovered.OrderBy(r => r.ActorId.Value, StringComparer.Ordinal)
                .Select(r => (r.ActorId, r.OwnerReference, r.ActivationId)));
    }
}
