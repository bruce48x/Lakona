using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;

namespace Lakona.Game.Cluster.Actors;

internal static class ActorDirectorySnapshotReader
{
    public const int PageSize = 256;

    // One invocation owns the entire attempt. The caller retries from offset zero
    // with a fresh session, never with records accumulated by an earlier attempt.
    public static async ValueTask<IReadOnlyList<ActorDirectoryRecord>?> ReadAsync(
        MembershipViewId requiredView,
        ActorDirectoryRange range,
        ClusterIncarnationId cluster,
        NodeReference? activationHost,
        Func<int, ValueTask<ActorDirectorySnapshotReply>> readPage)
    {
        var records = new List<ActorDirectoryRecord>();
        int? total = null;
        while (true)
        {
            var reply = await readPage(records.Count).ConfigureAwait(false);
            if (reply is null || reply.View < requiredView.Value)
                throw new ActorDirectoryUnavailableException("Missing or stale Actor Directory snapshot reply.");
            if (!reply.Available) return null;

            total ??= reply.TotalCount;
            if (reply.TotalCount != total || reply.TotalCount < records.Count || reply.Records is null)
                throw new ActorDirectoryUnavailableException("Inconsistent Actor Directory snapshot count.");
            var remaining = reply.TotalCount - records.Count;
            if (reply.Records.Count != Math.Min(remaining, PageSize) || reply.HasMore != (remaining > PageSize))
                throw new ActorDirectoryUnavailableException("Incomplete Actor Directory snapshot page sequence.");

            foreach (var dto in reply.Records)
            {
                var record = ActorDirectoryWire.DecodeRecord(dto);
                if (!range.Contains(record.ActorId) || record.OwnerReference.Cluster != cluster)
                    throw new ActorDirectoryUnavailableException("Snapshot claim is outside the requested cluster or range.");
                // Partitions may hold many hosts' claims. An activation catalog
                // can only establish the claims of its own process incarnation.
                if (activationHost is not null && record.OwnerReference != activationHost)
                    throw new ActorDirectoryUnavailableException("Activation snapshot returned another host's claim.");
                if (records.Count > 0) RequireSuccessor(records[^1], record);
                records.Add(record);
            }

            if (!reply.HasMore) return records;
        }
    }

    public static ActorDirectoryRecord[] CaptureClaims(
        IActorActivationSnapshotSource source, ActorDirectoryRange range, NodeReference owner)
    {
        // Membership has already selected this exact incarnation. A prior
        // process with the same stable node ID cannot contribute to its count.
        var records = source.CaptureRecoveryClaims()
            .Where(record => range.Contains(record.ActorId))
            .Where(record => record.OwnerReference.Node != owner.Node || record.OwnerReference == owner)
            .OrderBy(static record => record.ActorId.Value, StringComparer.Ordinal)
            .ToArray();
        for (var i = 0; i < records.Length; i++)
        {
            if (records[i].OwnerReference != owner || records[i].ActivationId.Value == Guid.Empty)
                throw new ActorDirectoryUnavailableException("Local activation snapshot contains an invalid claim.");
            if (i > 0) RequireSuccessor(records[i - 1], records[i]);
        }

        return records;
    }

    // Both senders sort by ordinal Actor ID. Strict order proves uniqueness
    // across page boundaries without keeping a second copy of the key set.
    private static void RequireSuccessor(ActorDirectoryRecord previous, ActorDirectoryRecord current)
    {
        if (string.CompareOrdinal(previous.ActorId.Value, current.ActorId.Value) >= 0)
            throw new ActorDirectoryUnavailableException("Actor Directory snapshot IDs are repeated or out of order.");
    }
}
