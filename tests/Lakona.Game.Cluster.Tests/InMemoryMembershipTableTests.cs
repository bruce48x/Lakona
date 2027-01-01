using Lakona.Game.Cluster.Membership;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

[Trait("Category", "InMemoryIntegration")]
public sealed class InMemoryMembershipTableTests : MembershipTableContractTests
{
    [Fact]
    public async Task Exhaustion_rejects_every_structural_write_without_changing_any_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = new InMemoryMembershipTable(new MembershipViewId(long.MaxValue - 1));
        var initial = await table.ReadOrCreateAsync(ct);
        MembershipTableEntry Entry(string node, long generation) => new(
            new NodeReference(initial.Cluster, new NodeId(node), NodeIncarnationId.New()),
            MembershipTableStatus.Joining, new NodeEndpoint("tcp://127.0.0.1:21001"),
            version: 1, iAmAliveTime: DateTimeOffset.UtcNow, generation: generation);
        var current = Entry("server", 1);
        Assert.True(await table.TryInsertAsync(current, initial.Version, ct));
        var full = await table.ReadOrCreateAsync(ct);
        Assert.Equal(long.MaxValue, full.Version.Value);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            table.TryInsertAsync(Entry("new", 1), full.Version, ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            table.TryReplaceAsync(current.Reference, current.Version, Entry("server", 2), full.Version, ct).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            table.TryUpdateAsync(current.WithStatus(MembershipTableStatus.Active), current.Version, full.Version, ct).AsTask());

        var unchanged = await table.ReadOrCreateAsync(ct);
        Assert.Equal(full.Version, unchanged.Version);
        Assert.Same(current, Assert.Single(unchanged.Entries));
        Assert.True(await table.TryUpdateIAmAliveAsync(current.Reference, current.IAmAliveTime.AddSeconds(1), ct));
    }

    private protected override ValueTask<IMembershipTable?> CreateTableAsync() =>
        new(new InMemoryMembershipTable());
}
