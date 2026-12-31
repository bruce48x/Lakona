using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;

namespace Lakona.Game.Cluster.Actors;

/// <summary>Checks the meaning of a directory reply before any caller can act on it.</summary>
internal static class ActorDirectoryWire
{
    public static ActorDirectoryOperationResult DecodeReply(
        int methodId,
        ActorDirectoryReply? reply,
        ClusterMembershipSnapshot requested,
        ActorId actorId,
        NodeReference? claimOwner,
        ActorActivationId? activation)
    {
        if (reply is null || reply.View < requested.View.Value)
            throw new ActorDirectoryUnavailableException("Actor Directory reply is missing or from a stale view.");

        var status = (ActorDirectoryOperationStatus)reply.Status;
        var view = new MembershipViewId(reply.View);
        if (status == ActorDirectoryOperationStatus.RefreshRequired && reply.Record is null)
            return new(status, view, null);
        if (status is not (ActorDirectoryOperationStatus.Applied or ActorDirectoryOperationStatus.ConditionFailed))
            throw new ActorDirectoryUnavailableException(
                $"Actor Directory method {methodId} returned unusable status {reply.Status}.");

        var record = reply.Record is null ? null : DecodeRecord(reply.Record);
        if (record is not null)
        {
            if (record.ActorId != actorId || record.OwnerReference.Cluster != requested.Cluster)
                throw new ActorDirectoryUnavailableException("Actor Directory replied for a different Actor or cluster.");
            // A newer view may legitimately contain a host we have not yet observed.
            if (view == requested.View
                && (!requested.TryGetMember(record.OwnerReference, out var member)
                    || member?.State != ClusterMemberState.Active))
                throw new ActorDirectoryUnavailableException("Actor Directory replied with an inactive host.");
        }

        var applied = status == ActorDirectoryOperationStatus.Applied;
        var matches = record is not null && record.OwnerReference == claimOwner && record.ActivationId == activation;
        var valid = methodId switch
        {
            ClusterProtocol.Methods.ActorDirectoryLookup => applied,
            // A competing registration (including an exact retry) returns the incumbent.
            ClusterProtocol.Methods.ActorDirectoryAcquire => applied ? matches : record is not null,
            ClusterProtocol.Methods.ActorDirectoryRelease => applied ? record is null : record is not null && !matches,
            _ => false
        };
        if (!valid)
            throw new ActorDirectoryUnavailableException(
                $"Actor Directory method {methodId} returned inconsistent evidence for {status}.");

        return new(status, view, record);
    }

    public static NodeReference DecodeClaimOwner(ActorDirectoryRequest request)
    {
        if (request.HostCluster == Guid.Empty || string.IsNullOrWhiteSpace(request.HostNode)
            || request.HostIncarnation == Guid.Empty || request.Activation == Guid.Empty)
            throw new ActorDirectoryUnavailableException("Actor Directory mutation requires an exact activation claim.");

        return new NodeReference(new ClusterIncarnationId(request.HostCluster), new NodeId(request.HostNode),
            new NodeIncarnationId(request.HostIncarnation));
    }

    public static ActorDirectoryRecord DecodeRecord(ActorDirectoryRecordDto? value)
    {
        if (value is null || string.IsNullOrWhiteSpace(value.ActorId)
            || value.HostCluster == Guid.Empty || string.IsNullOrWhiteSpace(value.HostNode)
            || value.HostIncarnation == Guid.Empty || value.Activation == Guid.Empty)
            throw new ActorDirectoryUnavailableException("Actor Directory returned an incomplete activation record.");

        return new ActorDirectoryRecord(
            ActorId.From(value.ActorId),
            new NodeReference(
                new ClusterIncarnationId(value.HostCluster),
                new NodeId(value.HostNode),
                new NodeIncarnationId(value.HostIncarnation)),
            new ActorActivationId(value.Activation),
            DateTimeOffset.UtcNow);
    }
}
