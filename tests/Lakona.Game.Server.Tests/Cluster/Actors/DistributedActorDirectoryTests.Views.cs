using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Tests.Testing;
using Xunit;

namespace Lakona.Game.Server.Tests.Cluster.Actors;

public sealed partial class DistributedActorDirectoryTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(true, 5)]
    public async Task One_publication_between_view_check_and_subscription_is_sufficient(bool refresh, long published)
    {
        var local = Reference("local", 1);
        var source = new PublishingMembership(local, published);
        using var directory = new DistributedActorDirectory(source, new RejectingClientFactory(),
            TestLocalIdentity.Observed(local), membershipRefresher: refresh ? source : null);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            var installing = directory.EnsureViewAsync(new MembershipViewId(2), stop.Token).AsTask();
            // Registration after the target view would wait for a publication that never comes.
            Assert.Equal(new MembershipViewId(1), source.WaitedAfter);
            await installing.WaitAsync(TimeSpan.FromSeconds(5), stop.Token);
            Assert.Equal(refresh ? 1 : 0, source.Refreshes);
            var actor = ActorId.From("published");
            Assert.True((await directory.AcquireAsync(actor, local, ActorActivationId.New(), stop.Token)).Acquired);
            Assert.Equal(new MembershipViewId(published), source.Current.View);
        }
        finally { await stop.CancelAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Below_target_view_wait_ends_on_caller_cancellation_or_directory_stop(bool stopping)
    {
        var local = Reference("local", 1);
        var source = new PublishingMembership(local, 2);
        using var directory = new DistributedActorDirectory(source, new RejectingClientFactory(),
            TestLocalIdentity.Observed(local));
        var ct = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var installing = directory.EnsureViewAsync(new MembershipViewId(3), caller.Token).AsTask();
            Assert.Equal(new MembershipViewId(2), source.WaitedAfter);
            Assert.False(installing.IsCompleted);
            if (stopping)
            {
                await directory.StopAsync(ct);
                await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(() =>
                    installing.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.False(caller.IsCancellationRequested);
            }
            else
            {
                await caller.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    installing.WaitAsync(TimeSpan.FromSeconds(5), ct));
                await directory.EnsureViewAsync(new MembershipViewId(2), ct);
            }
        }
        finally { await caller.CancelAsync(); }
    }

    private sealed class PublishingMembership(NodeReference local, long published)
        : IClusterMembership, IClusterMembershipRefresher
    {
        private readonly ClusterMembershipState state = new(Snapshot(1, Active(local)));
        private int reads;

        public MembershipViewId? WaitedAfter { get; private set; }
        public int Refreshes { get; private set; }

        public ClusterMembershipSnapshot Current
        {
            get
            {
                var observed = state.Current;
                // Return the snapshot that preceded the update, as a racing reader would.
                if (Interlocked.Increment(ref reads) == 2)
                    state.Publish(new MembershipTableSnapshotProjection(new MembershipTableSnapshot(
                        Cluster, null, new MembershipViewId(published),
                        [new MembershipTableEntry(local, MembershipTableStatus.Active,
                            Active(local).ClusterEndpoint, 1, DateTimeOffset.UnixEpoch)])));
                return observed;
            }
        }

        public ValueTask RefreshAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Refreshes++;
            return default;
        }

        public ValueTask<ClusterMembershipSnapshot> WaitForChangeAsync(
            MembershipViewId after, CancellationToken cancellationToken = default)
        {
            WaitedAfter = after;
            return state.WaitForChangeAsync(after, cancellationToken);
        }
    }
}
