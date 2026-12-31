namespace Lakona.Game.Cluster.Membership;

internal sealed partial class MembershipTableManager
{
    internal readonly record struct JoiningSample(int Count, TimeSpan OldestAge, NodeReference? Withdrawn = null);

    // ClusterMembershipSnapshot orders names ordinally and then by incarnation.
    internal static bool OwnsMaintenance(ClusterMembershipSnapshot snapshot, NodeReference local) =>
        snapshot.Members.FirstOrDefault(static member => member.State == ClusterMemberState.Active)?.Reference == local;

    // Only a periodic refresh may reclaim a slot. On-demand refreshes, an
    // unadmitted process at capacity and ordinary cleanup are read-only here.
    internal async ValueTask<JoiningSample?> MaintainJoiningAsync(
        TimeSpan allowedMiss, CancellationToken cancellationToken)
    {
        if (allowedMiss <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(allowedMiss));
        var (snapshot, observer) = await ReadLocalAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var projection = new MembershipTableSnapshotProjection(snapshot);
        membership.Publish(projection);
        if (observer.Status != MembershipTableStatus.Active || !OwnsMaintenance(projection.Snapshot, Local))
            return null;

        var now = timeProvider.GetUtcNow();
        var sample = MeasureJoining(snapshot, now, out var oldestHeartbeat);
        if (oldestHeartbeat is null || now - oldestHeartbeat.IAmAliveTime <= allowedMiss) return sample;

        // Bound work to one attempt per refresh. The view fences changes to
        // the observer or target. The Dead CAS also compares the heartbeat.
        var committed = await table.TryUpdateAsync(
            oldestHeartbeat.WithStatus(MembershipTableStatus.Dead),
            oldestHeartbeat.Version, snapshot.Version, cancellationToken).ConfigureAwait(false);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return committed ? sample with { Withdrawn = oldestHeartbeat.Reference } : sample;
    }

    private static JoiningSample MeasureJoining(
        MembershipTableSnapshot snapshot, DateTimeOffset now, out MembershipTableEntry? oldestHeartbeat)
    {
        oldestHeartbeat = null;
        var count = 0;
        var oldestAge = TimeSpan.Zero;
        foreach (var entry in snapshot.Entries)
        {
            if (entry.Status != MembershipTableStatus.Joining) continue;
            count++;
            var age = now - entry.StartTime;
            if (age > oldestAge) oldestAge = age;
            if (oldestHeartbeat is null || entry.IAmAliveTime < oldestHeartbeat.IAmAliveTime)
                oldestHeartbeat = entry;
        }
        return new JoiningSample(count, oldestAge);
    }
}
