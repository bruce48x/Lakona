namespace Lakona.Game.Cluster.Membership;

public interface IMembershipTable
{
    ValueTask<MembershipTableGeneration> AllocateGenerationAsync(
        string buildTag,
        CancellationToken cancellationToken = default);

    ValueTask<MembershipTableSnapshot> ReadOrCreateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// A successful join records the highest committed generation of this stable
    /// node in this cluster incarnation, atomically with the row and view. Cleanup
    /// of Dead rows must preserve that record. Ordinary CAS conflicts return false.
    /// </summary>
    /// <exception cref="ClusterMembershipFencedException">An otherwise eligible
    /// insert would reuse or regress a previously committed generation.</exception>
    ValueTask<bool> TryInsertAsync(MembershipTableEntry entry, MembershipViewId expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Replaces the exact live row and advances the same durable
    /// per-node generation record as <see cref="TryInsertAsync"/> in one commit.</summary>
    ValueTask<bool> TryReplaceAsync(NodeReference previous, long expectedPreviousVersion, MembershipTableEntry replacement, MembershipViewId expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically updates structural fields while preserving the stored heartbeat.
    /// A transition to Dead also requires the stored IAmAliveTime to equal the
    /// proposal's IAmAliveTime; on conflict, callers must reread and reconsider death.
    /// </summary>
    ValueTask<bool> TryUpdateAsync(MembershipTableEntry entry, long expectedEntryVersion, MembershipViewId expectedVersion, CancellationToken cancellationToken = default);

    ValueTask<bool> TryUpdateIAmAliveAsync(NodeReference reference, DateTimeOffset timestamp, CancellationToken cancellationToken = default);

    ValueTask<int> CleanupDefunctAsync(DateTimeOffset before, int maximumRows, CancellationToken cancellationToken = default);
}

public readonly record struct MembershipTableGeneration(
    ClusterIncarnationId Cluster,
    long Value);
