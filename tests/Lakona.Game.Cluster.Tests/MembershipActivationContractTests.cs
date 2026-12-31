using Lakona.Game.Cluster.Membership;
using Xunit;

namespace Lakona.Game.Cluster.Tests;

public abstract partial class MembershipTableContractTests
{
    [Theory]
    [InlineData(601, 0)]
    [InlineData(0, 601)]
    public Task Slow_startup_preserves_start_time_and_activates_with_fresh_evidence(int beforeJoin, int beforeActivation) =>
        RunAsync(async (table, ct) =>
        {
            var clock = new StartupClock();
            var started = clock.Now;
            var manager = StartupManager(table, clock);
            clock.Now = started.AddSeconds(beforeJoin);
            var target = await manager.JoinAsync(ct);
            var joined = await table.ReadOrCreateAsync(ct);
            var joining = Assert.Single(joined.Entries);
            Assert.Equal(started, joining.StartTime);
            Assert.Equal(clock.Now, joining.IAmAliveTime);

            clock.Now = clock.Now.AddSeconds(beforeActivation);
            await manager.ActivateAsync(null, [], [], ct);
            var active = await table.ReadOrCreateAsync(ct);
            Assert.Equal(joined.Version.Value + 1, active.Version.Value);
            var entry = Assert.Single(active.Entries);
            Assert.Equal(started, entry.StartTime);
            Assert.Equal(clock.Now, entry.IAmAliveTime);
            Assert.Equal(MembershipTableStatus.Active, entry.Status);
            var observer = StartupManager(table, clock, "observer");
            await observer.JoinAsync(ct);
            Assert.False(await observer.TryMarkDefunctAsync(target, TimeSpan.FromMinutes(10), ct));
        });

    [Theory]
    [InlineData("rejected")]
    [InlineData("lost-heartbeat")]
    [InlineData("lost-activation")]
    public Task Activation_retries_require_fresh_evidence_even_after_a_lost_response(string failure) =>
        RunAsync(async (table, ct) =>
        {
            var clock = new StartupClock();
            var intercepted = new InterceptedTable(table);
            var manager = StartupManager(intercepted, clock);
            await manager.JoinAsync(ct);
            clock.Now = clock.Now.AddMinutes(11);
            if (failure == "lost-activation")
                intercepted.AfterActivation = () => throw new IOException("Lost activation response.");
            else
                intercepted.Heartbeat = async (reference, timestamp, token) =>
                {
                    if (failure == "rejected") return false;
                    Assert.True(await table.TryUpdateIAmAliveAsync(reference, timestamp, token));
                    throw new IOException("Lost heartbeat response.");
                };

            var error = await Record.ExceptionAsync(() => manager.ActivateAsync(null, [], [], ct).AsTask());
            if (failure == "rejected") Assert.IsType<InvalidOperationException>(error);
            else Assert.IsType<IOException>(error);
            var first = Assert.Single((await table.ReadOrCreateAsync(ct)).Entries);
            Assert.Equal(failure == "lost-activation" ? MembershipTableStatus.Active : MembershipTableStatus.Joining,
                first.Status);

            intercepted.Heartbeat = null;
            intercepted.AfterActivation = null;
            clock.Now = clock.Now.AddMinutes(11);
            await manager.ActivateAsync(null, [], [], ct);
            var retry = Assert.Single((await table.ReadOrCreateAsync(ct)).Entries);
            Assert.Equal(clock.Now, retry.IAmAliveTime);
            Assert.Equal(MembershipTableStatus.Active, retry.Status);
            Assert.Equal(first.Reference, retry.Reference);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Activation_verifies_the_winner_of_a_heartbeat_race(bool replaced) =>
        RunAsync(async (table, ct) =>
        {
            var clock = new StartupClock();
            var intercepted = new InterceptedTable(table);
            var manager = StartupManager(intercepted, clock);
            var original = await manager.JoinAsync(ct);
            clock.Now = clock.Now.AddMinutes(11);
            var later = clock.Now.AddMinutes(1);
            intercepted.Heartbeat = async (reference, timestamp, token) =>
            {
                Assert.Equal(original, reference);
                if (replaced) await StartupManager(table, clock).JoinAsync(token);
                else Assert.True(await table.TryUpdateIAmAliveAsync(reference, later, token));
                return await table.TryUpdateIAmAliveAsync(reference, timestamp, token);
            };

            if (replaced)
            {
                await Assert.ThrowsAsync<ClusterMembershipFencedException>(() =>
                    manager.ActivateAsync(null, [], [], ct).AsTask());
                var rows = (await table.ReadOrCreateAsync(ct)).Entries;
                Assert.Equal(MembershipTableStatus.Dead, rows.Single(e => e.Reference == original).Status);
                Assert.Equal(MembershipTableStatus.Joining, rows.Single(e => e.Reference != original).Status);
            }
            else
            {
                await manager.ActivateAsync(null, [], [], ct);
                Assert.Equal(later, Assert.Single((await table.ReadOrCreateAsync(ct)).Entries).IAmAliveTime);
            }
        });

    [Fact]
    public Task Descriptor_refresh_and_clock_rollback_preserve_the_previous_heartbeat() => RunAsync(async (table, ct) =>
    {
        var clock = new StartupClock();
        var manager = StartupManager(table, clock);
        var local = await manager.JoinAsync(ct);
        var joined = clock.Now;
        clock.Now = joined.AddSeconds(-30);
        await manager.ActivateAsync(null, [], [], ct);
        Assert.Equal(joined, Assert.Single((await table.ReadOrCreateAsync(ct)).Entries).IAmAliveTime);
        clock.Now = joined.AddMinutes(3);
        var descriptor = new ClusterMember(local, ClusterMemberState.Active,
            new NodeEndpoint("tcp://127.0.0.1:22001"), new Dictionary<string, string> { ["role"] = "gateway" });
        await manager.RefreshDescriptorAsync(descriptor, ct);
        var current = Assert.Single((await table.ReadOrCreateAsync(ct)).Entries);
        Assert.Equal("gateway", current.Labels["role"]);
        Assert.Equal(joined, current.IAmAliveTime);
    });

    private static MembershipTableManager StartupManager(IMembershipTable table, TimeProvider time, string name = "slow") =>
        new(new NodeId(name), NodeIncarnationId.New(), new NodeEndpoint("tcp://127.0.0.1:22001"),
            new ClusterBuildTag(BuildTag), table, new ClusterMembershipState(), time);

    private sealed class StartupClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
