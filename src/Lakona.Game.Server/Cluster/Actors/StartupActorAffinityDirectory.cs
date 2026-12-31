using System.Collections.Concurrent;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using MemoryPack;

namespace Lakona.Game.Cluster.Actors;

internal sealed class StartupActorAffinityDirectory(
    IClusterMembership membership,
    IClusterClientFactory clients,
    LocalActorNodeIdentity localNode) : IStartupActorAffinityDirectory
{
    internal const int MaximumRowsPerShard = 4096;
    private static int LookupId => ClusterProtocol.Methods.StartupAffinityLookup;
    private static int BindId => ClusterProtocol.Methods.StartupAffinityBind;
    private static int CatalogLookupId => ClusterProtocol.Methods.StartupAffinityCatalogLookup;
    private static int RetainId => ClusterProtocol.Methods.StartupAffinityRetain;
    private static int OwnerSnapshotId => ClusterProtocol.Methods.StartupAffinityOwnerSnapshot;
    private static readonly RpcMethod<AffinityRequest, AffinityReply> LookupRpc = new(ClusterProtocol.ServiceId, LookupId, "StartupAffinity", "Lookup");
    private static readonly RpcMethod<AffinityRequest, AffinityReply> BindRpc = new(ClusterProtocol.ServiceId, BindId, "StartupAffinity", "Bind");
    private static readonly RpcMethod<AffinityRequest, AffinityReply> CatalogLookupRpc = new(ClusterProtocol.ServiceId, CatalogLookupId, "StartupAffinity", "CatalogLookup");
    private static readonly RpcMethod<AffinityRequest, AffinityReply> RetainRpc = new(ClusterProtocol.ServiceId, RetainId, "StartupAffinity", "Retain");
    private static readonly RpcMethod<AffinityRequest, AffinityReply> OwnerSnapshotRpc = new(ClusterProtocol.ServiceId, OwnerSnapshotId, "StartupAffinity", "OwnerSnapshot");
    private readonly AffinityShard[] shards =
        Enumerable.Range(0, StartupActorAffinityLayout.ShardCount).Select(_ => new AffinityShard()).ToArray();
    private readonly AffinityShard[] catalog =
        Enumerable.Range(0, StartupActorAffinityLayout.ShardCount).Select(_ => new AffinityShard()).ToArray();
    private readonly SemaphoreSlim[] recoveryGates = Enumerable.Range(0, StartupActorAffinityLayout.ShardCount)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async ValueTask<StartupActorAffinityRecord?> LookupAsync(ActorId id, CancellationToken cancellationToken)
        => FromReply(id, await RouteAsync(LookupRpc, Request(id), cancellationToken).ConfigureAwait(false));

    public async ValueTask<StartupActorAffinityRecord> BindAsync(
        ActorId id, NodeReference target, string actorName, string policyHash,
        CancellationToken cancellationToken)
    {
        var request = Request(id, target);
        request.ActorName = actorName;
        request.PolicyHash = policyHash;
        var result = FromReply(id, await RouteAsync(BindRpc, request, cancellationToken).ConfigureAwait(false));
        return result is { Pending: false, Generation: > 0 } ? result
            : throw new ActorDirectoryUnavailableException("Startup affinity bind returned no confirmed target.");
    }

    private async ValueTask<AffinityReply> RouteAsync(RpcMethod<AffinityRequest, AffinityReply> method, AffinityRequest request, CancellationToken ct)
    {
        var snapshot = membership.Current;
        var id = ActorId.From(request.Id);
        var owner = StartupActorAffinityLayout.GetOwner(StartupActorAffinityLayout.GetShard(id), snapshot)
            ?? throw new StartupActorUnavailableException(typeof(IActor));
        StampAuthority(request, owner, snapshot.View);
        if (owner.Node == localNode.NodeId) return await HandleAsync(method, request, ct).ConfigureAwait(false);
        var member = snapshot.Members.Single(value => value.Reference == owner);
        var client = await clients.GetClientAsync(new RouteLocation(new RouteKey("startup-affinity"), owner, snapshot.View, member.ClusterEndpoint), ct).ConfigureAwait(false);
        return await client.CallAsync(method, request, ct).ConfigureAwait(false);
    }

    internal async ValueTask<AffinityReply> HandleAsync(RpcMethod<AffinityRequest, AffinityReply> method, AffinityRequest request, CancellationToken ct)
    {
        var snapshot = membership.Current;
        var id = ActorId.From(request.Id);
        var shardId = request.Shard >= 0 ? request.Shard : StartupActorAffinityLayout.GetShard(id);
        if ((uint)shardId >= StartupActorAffinityLayout.ShardCount)
            throw new ActorDirectoryUnavailableException("Startup affinity shard is invalid.");
        var owner = StartupActorAffinityLayout.GetOwner(shardId, snapshot);
        var authority = Authority(request);
        if (owner != authority) throw new ActorDirectoryUnavailableException("Startup affinity authority stamp is stale.");
        if (request.View > snapshot.View.Value)
            throw new ActorDirectoryUnavailableException("Startup affinity participant has not reached the requested Membership view.");
        if (method.MethodId == OwnerSnapshotId)
            return Reply(shards[shardId].HandoffSnapshot(authority, new MembershipViewId(request.View)));
        if (method.MethodId == CatalogLookupId || method.MethodId == RetainId)
        {
            if (method.MethodId == RetainId && Target(request) != snapshot.Members
                    .SingleOrDefault(member => member.Reference.Node == localNode.NodeId)?.Reference)
                throw new ActorDirectoryUnavailableException("Startup affinity catalog retain reached the wrong exact replica.");
            var replica = catalog[shardId];
            if (method.MethodId == CatalogLookupId)
            {
                if (request.Shard >= 0)
                    return Reply(replica.FenceAndSnapshot(authority, new MembershipViewId(request.View)));
                return Reply(replica.FenceAndLookup(authority, new MembershipViewId(request.View), id), false);
            }
            var retained = replica.FencedBind(authority, new MembershipViewId(request.View), id, Target(request), Math.Max(1, request.Generation));
            return Reply(retained, true);
        }
        if (owner?.Node != localNode.NodeId) return new AffinityReply();
        await EnsureOwnerShardAsync(shardId, owner, snapshot, ct).ConfigureAwait(false);
        if (method.MethodId == LookupId)
        {
            return Reply(LocalLookup(id), false);
        }
        var shard = shards[shardId];
        var existing = shard.Lookup(id);
        if (existing is not null && snapshot.TryGetMember(existing.Target, out var current))
        {
            // Withdrawing a descriptor changes availability, never ownership.
            if (!StartupActorIdentity.CanServe(current, request.ActorName, request.PolicyHash))
                throw new StartupActorUnavailableException(typeof(IActor));
            if (existing.Pending)
            {
                var confirmed = await ConfirmAsync(shard, owner, existing, snapshot, request, ct).ConfigureAwait(false);
                return Reply(confirmed, false);
            }
            return Reply(existing, false);
        }

        var target = Target(request);
        if (!snapshot.TryGetMember(target, out var member)
            || !StartupActorIdentity.CanServe(member, request.ActorName, request.PolicyHash))
            throw new StartupActorUnavailableException(typeof(IActor));
        var pending = shard.Reserve(owner, snapshot.View, id, existing, target);
        return Reply(await ConfirmAsync(shard, owner, pending, snapshot, request, ct).ConfigureAwait(false), true);
    }

    private async ValueTask<StartupActorAffinityRecord> ConfirmAsync(
        AffinityShard shard,
        NodeReference owner,
        StartupActorAffinityRecord pending,
        ClusterMembershipSnapshot snapshot,
        AffinityRequest request,
        CancellationToken ct)
    {
        var id = pending.AffinityId;
        var retained = await RetainAsync(id, pending.Target, pending.Generation, snapshot, ct).ConfigureAwait(false);
        if (retained != (pending with { Pending = false }))
            throw new ActorDirectoryUnavailableException("Startup affinity replica did not confirm this exact generation.");

        var current = membership.Current;
        if (StartupActorAffinityLayout.GetOwner(StartupActorAffinityLayout.GetShard(id), current) != owner
            || !current.TryGetMember(pending.Target, out var member) || member?.State != ClusterMemberState.Active)
            throw new ActorDirectoryUnavailableException("Startup affinity ownership changed during retention.");
        var confirmed = shard.Confirm(owner, pending);
        if (!StartupActorIdentity.CanServe(member, request.ActorName, request.PolicyHash))
            throw new StartupActorUnavailableException(typeof(IActor));
        return confirmed;
    }

    private async ValueTask EnsureOwnerShardAsync(
        int shardId,
        NodeReference owner,
        ClusterMembershipSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var shard = shards[shardId];
        if (shard.TryAdvance(owner, snapshot.View)) return;
        await recoveryGates[shardId].WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (shard.TryAdvance(owner, snapshot.View)) return;
            var recovered = new List<StartupActorAffinityRecord>();
            // Startup affinity volume is intentionally small. Recovering the
            // complete shard makes the capacity bound and generation lineage
            // part of the handoff instead of reconstructing one key at a time.
            foreach (var member in snapshot.Members.Where(static value => value.State == ClusterMemberState.Active))
            {
                var ownerRows = await ReadOwnerShardAsync(shardId, member, owner, snapshot, cancellationToken)
                    .ConfigureAwait(false);
                var rows = await ReadCatalogShardAsync(shardId, member, owner, snapshot, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var row in ownerRows.Concat(rows))
                {
                    var existing = recovered.FirstOrDefault(value => value.AffinityId == row.AffinityId);
                    if (existing is not null && existing.Generation == row.Generation && existing.Target != row.Target)
                        throw new ActorDirectoryUnavailableException($"Conflicting Startup affinity generation for '{row.AffinityId.Value}'.");
                    if (existing is null || row.Generation > existing.Generation
                        || row.Generation == existing.Generation && existing.Pending && !row.Pending)
                    {
                        if (existing is not null) recovered.Remove(existing);
                        recovered.Add(row);
                    }
                }
            }
            var current = membership.Current;
            if (StartupActorAffinityLayout.GetOwner(shardId, current) != owner || current.View.Value > snapshot.View.Value + 1)
                throw new ActorDirectoryUnavailableException("Startup affinity ownership changed during recovery.");
            shard.Activate(owner, current.View, recovered);
        }
        finally { recoveryGates[shardId].Release(); }
    }

    private async ValueTask<IReadOnlyList<StartupActorAffinityRecord>> ReadOwnerShardAsync(
        int shardId,
        ClusterMember member,
        NodeReference authority,
        ClusterMembershipSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (member.Reference == authority) return [];
        if (member.Reference.Node == localNode.NodeId)
            return shards[shardId].HandoffSnapshot(authority, snapshot.View);
        var client = await clients.GetClientAsync(
            new RouteLocation(new RouteKey("startup-affinity-owner"), member.Reference, snapshot.View, member.ClusterEndpoint),
            cancellationToken).ConfigureAwait(false);
        var request = Request(ActorId.From($"@startup-affinity-shard/{shardId}"));
        request.Shard = shardId;
        StampAuthority(request, authority, snapshot.View);
        var reply = await client.CallAsync(OwnerSnapshotRpc, request, cancellationToken).ConfigureAwait(false);
        return reply.Rows.Select(FromDto).ToArray();
    }

    private async ValueTask<IReadOnlyList<StartupActorAffinityRecord>> ReadCatalogShardAsync(
        int shardId,
        ClusterMember member,
        NodeReference authority,
        ClusterMembershipSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (member.Reference.Node == localNode.NodeId)
        {
            var local = catalog[shardId];
            return local.FenceAndSnapshot(authority, snapshot.View);
        }
        var client = await clients.GetClientAsync(
            new RouteLocation(new RouteKey("startup-affinity-catalog"), member.Reference, snapshot.View, member.ClusterEndpoint),
            cancellationToken).ConfigureAwait(false);
        var request = Request(ActorId.From($"@startup-affinity-shard/{shardId}"));
        request.Shard = shardId;
        StampAuthority(request, authority, snapshot.View);
        var reply = await client.CallAsync(CatalogLookupRpc, request, cancellationToken).ConfigureAwait(false);
        return reply.Rows.Select(FromDto).ToArray();
    }

    private async ValueTask<StartupActorAffinityRecord> RetainAsync(ActorId id, NodeReference target, long generation, ClusterMembershipSnapshot snapshot, CancellationToken ct)
    {
        if (target.Node == localNode.NodeId)
        {
            var localAuthority = StartupActorAffinityLayout.GetOwner(StartupActorAffinityLayout.GetShard(id), snapshot)
                ?? throw new ActorDirectoryUnavailableException("Startup affinity has no Ready owner.");
            var local = catalog[StartupActorAffinityLayout.GetShard(id)];
            return local.FencedBind(localAuthority, snapshot.View, id, target, generation);
        }
        var member = snapshot.Members.Single(value => value.Reference == target);
        var client = await clients.GetClientAsync(new RouteLocation(new RouteKey("startup-affinity-catalog"), target, snapshot.View, member.ClusterEndpoint), ct).ConfigureAwait(false);
        var request = Request(id, target); request.Generation = generation;
        var authority = StartupActorAffinityLayout.GetOwner(StartupActorAffinityLayout.GetShard(id), snapshot)
            ?? throw new ActorDirectoryUnavailableException("Startup affinity has no Ready owner.");
        StampAuthority(request, authority, snapshot.View);
        var reply = await client.CallAsync(RetainRpc, request, ct).ConfigureAwait(false);
        if (!reply.Applied || !reply.Found || reply.Cluster == Guid.Empty || reply.Incarnation == Guid.Empty
            || string.IsNullOrWhiteSpace(reply.Node))
            throw new ActorDirectoryUnavailableException("Startup affinity retention was not confirmed by the requested replica.");
        return FromReply(id, reply)!;
    }

    private static void StampAuthority(AffinityRequest request, NodeReference authority, MembershipViewId view)
    {
        request.View = view.Value;
        request.AuthorityCluster = authority.Cluster.Value;
        request.AuthorityNode = authority.Node.Value;
        request.AuthorityIncarnation = authority.Incarnation.Value;
    }

    private StartupActorAffinityRecord? LocalLookup(ActorId id) => shards[StartupActorAffinityLayout.GetShard(id)].Lookup(id);
    internal static void Bind(RpcServiceRegistry registry, StartupActorAffinityDirectory directory)
    {
        var service = registry.RegisterSingleton(ClusterProtocol.ServiceId, directory, serviceName: "StartupAffinity");
        service.Register<AffinityRequest, AffinityReply>(LookupId, static (d, r, ct) => d.HandleAsync(LookupRpc, r, ct), "Lookup");
        service.Register<AffinityRequest, AffinityReply>(BindId, static (d, r, ct) => d.HandleAsync(BindRpc, r, ct), "Bind");
        service.Register<AffinityRequest, AffinityReply>(CatalogLookupId, static (d, r, ct) => d.HandleAsync(CatalogLookupRpc, r, ct), "CatalogLookup");
        service.Register<AffinityRequest, AffinityReply>(RetainId, static (d, r, ct) => d.HandleAsync(RetainRpc, r, ct), "Retain");
        service.Register<AffinityRequest, AffinityReply>(OwnerSnapshotId, static (d, r, ct) => d.HandleAsync(OwnerSnapshotRpc, r, ct), "OwnerSnapshot");
    }

    private static AffinityRequest Request(ActorId id, NodeReference? target = null) => new() { Id = id.Value, Cluster = target?.Cluster.Value ?? Guid.Empty, Node = target?.Node.Value ?? "", Incarnation = target?.Incarnation.Value ?? Guid.Empty };
    private static NodeReference Target(AffinityRequest value) => new(new(value.Cluster), new(value.Node), new(value.Incarnation));
    private static NodeReference Authority(AffinityRequest value) => new(new(value.AuthorityCluster), new(value.AuthorityNode), new(value.AuthorityIncarnation));
    private static AffinityReply Reply(StartupActorAffinityRecord? value, bool applied) => new() { Found = value is not null, Applied = applied, Cluster = value?.Target.Cluster.Value ?? Guid.Empty, Node = value?.Target.Node.Value ?? "", Incarnation = value?.Target.Incarnation.Value ?? Guid.Empty, Generation = value?.Generation ?? 0, Pending = value?.Pending ?? false };
    private static AffinityReply Reply(IReadOnlyList<StartupActorAffinityRecord> values) => new()
    {
        Rows = values.Select(value => new AffinityRow
        {
            Id = value.AffinityId.Value,
            Cluster = value.Target.Cluster.Value,
            Node = value.Target.Node.Value,
            Incarnation = value.Target.Incarnation.Value,
            Generation = value.Generation,
            Pending = value.Pending
        }).ToArray()
    };
    private static StartupActorAffinityRecord? FromReply(ActorId id, AffinityReply reply) => !reply.Found ? null : new(id, new(new(reply.Cluster), new(reply.Node), new(reply.Incarnation)), reply.Generation, reply.Pending);
    private static StartupActorAffinityRecord FromDto(AffinityRow value) => new(ActorId.From(value.Id), new(new(value.Cluster), new(value.Node), new(value.Incarnation)), value.Generation, value.Pending);

    internal sealed class AffinityShard
    {
        private readonly object gate = new();
        private readonly Dictionary<ActorId, StartupActorAffinityRecord> records = new();
        private NodeReference? authority;
        private MembershipViewId authorityView;
        private NodeReference? sealedForOwner;
        private MembershipViewId sealedAtView;
        private StartupActorAffinityRecord[]? sealedSnapshot;

        public bool TryAdvance(NodeReference owner, MembershipViewId view)
        {
            lock (gate)
            {
                if (authority != owner || view.Value > authorityView.Value + 1) return false;
                if (view.Value > authorityView.Value) authorityView = view;
                return true;
            }
        }

        public StartupActorAffinityRecord? FenceAndLookup(NodeReference owner, MembershipViewId view, ActorId id)
        {
            lock (gate)
            {
                FenceUnderLock(owner, view);
                return records.GetValueOrDefault(id);
            }
        }

        public IReadOnlyList<StartupActorAffinityRecord> FenceAndSnapshot(NodeReference owner, MembershipViewId view)
        {
            lock (gate)
            {
                FenceUnderLock(owner, view);
                return records.Values.ToArray();
            }
        }

        public StartupActorAffinityRecord FencedBind(NodeReference owner, MembershipViewId view, ActorId id, NodeReference target, long generation)
        {
            lock (gate)
            {
                FenceUnderLock(owner, view);
                return BindUnderLock(id, target, generation, pending: false);
            }
        }

        private void FenceUnderLock(NodeReference owner, MembershipViewId view)
        {
            if (view.Value < authorityView.Value || (view.Value == authorityView.Value && authority is not null && authority != owner))
                throw new ActorDirectoryUnavailableException("Startup affinity catalog authority is stale.");
            authority = owner;
            authorityView = view;
        }

        public void Activate(NodeReference owner, MembershipViewId view, IReadOnlyList<StartupActorAffinityRecord> recovered)
        {
            lock (gate)
            {
                if (recovered.Count > MaximumRowsPerShard)
                    throw new StartupActorSelectionException(typeof(IActor), "Startup Actor affinity shard capacity is exhausted during recovery.");
                records.Clear();
                foreach (var row in recovered) records.Add(row.AffinityId, row);
                authority = owner;
                authorityView = view;
                sealedForOwner = null;
                sealedSnapshot = null;
            }
        }

        public IReadOnlyList<StartupActorAffinityRecord> HandoffSnapshot(NodeReference newOwner, MembershipViewId view)
        {
            lock (gate)
            {
                if (sealedForOwner == newOwner && sealedSnapshot is not null)
                {
                    if (view.Value < sealedAtView.Value)
                        throw new ActorDirectoryUnavailableException("Startup affinity owner handoff retry is stale.");
                    return sealedSnapshot;
                }
                if (authority is null || authority == newOwner) return [];
                if (view.Value < authorityView.Value)
                    throw new ActorDirectoryUnavailableException("Startup affinity owner handoff view is stale.");
                sealedForOwner = newOwner;
                sealedAtView = view;
                sealedSnapshot = records.Values.ToArray();
                authority = newOwner;
                authorityView = view;
                return sealedSnapshot;
            }
        }

        public StartupActorAffinityRecord? Lookup(ActorId id)
        {
            lock (gate) return records.GetValueOrDefault(id);
        }

        public StartupActorAffinityRecord Reserve(
            NodeReference owner, MembershipViewId view, ActorId id,
            StartupActorAffinityRecord? observed, NodeReference target)
        {
            lock (gate)
            {
                if (authority != owner || authorityView != view || records.GetValueOrDefault(id) != observed)
                    throw new ActorDirectoryUnavailableException("Startup affinity changed before reservation.");
                return BindUnderLock(id, target, checked((observed?.Generation ?? 0) + 1), pending: true);
            }
        }

        public StartupActorAffinityRecord Confirm(NodeReference owner, StartupActorAffinityRecord pending)
        {
            lock (gate)
            {
                // The reply cannot reserve a newer generation or change its target.
                // Concurrent confirmation of the same reservation is idempotent.
                var current = records.GetValueOrDefault(pending.AffinityId);
                if (authority != owner || current?.Generation != pending.Generation || current.Target != pending.Target)
                    throw new ActorDirectoryUnavailableException("Startup affinity changed before confirmation.");
                return BindUnderLock(pending.AffinityId, pending.Target, pending.Generation, pending: false);
            }
        }

        private StartupActorAffinityRecord BindUnderLock(ActorId id, NodeReference target, long generation, bool pending)
        {
            if (sealedForOwner is not null)
                throw new ActorDirectoryUnavailableException("Startup affinity shard is sealed for handoff.");
            if (records.TryGetValue(id, out var existing))
            {
                if (existing.Generation > generation) return existing;
                if (existing.Generation == generation && existing.Target != target)
                    throw new ActorDirectoryUnavailableException($"Conflicting Startup affinity generation for '{id.Value}'.");
                if (existing.Generation == generation && (!existing.Pending || pending)) return existing;
            }
            else if (records.Count >= MaximumRowsPerShard)
            {
                throw new StartupActorSelectionException(typeof(IActor), "Startup Actor affinity shard capacity is exhausted.");
            }
            var record = new StartupActorAffinityRecord(id, target, generation, pending);
            records[id] = record;
            return record;
        }
    }
}

[MemoryPackable(GenerateType.VersionTolerant)]
internal sealed partial class AffinityRequest
{
    [MemoryPackOrder(0)] public string Id { get; set; } = "";
    [MemoryPackOrder(1)] public long View { get; set; }
    [MemoryPackOrder(2)] public Guid Cluster { get; set; }
    [MemoryPackOrder(3)] public string Node { get; set; } = "";
    [MemoryPackOrder(4)] public Guid Incarnation { get; set; }
    [MemoryPackOrder(5)] public long Generation { get; set; }
    [MemoryPackOrder(6)] public Guid AuthorityCluster { get; set; }
    [MemoryPackOrder(7)] public string AuthorityNode { get; set; } = "";
    [MemoryPackOrder(8)] public Guid AuthorityIncarnation { get; set; }
    [MemoryPackOrder(9)] public string ActorName { get; set; } = "";
    [MemoryPackOrder(10)] public string PolicyHash { get; set; } = "";
    // Reserved for rolling compatibility with peers which still send the removed
    // Startup Actor Hotfix-version field. Affinity ownership never reads it.
    [MemoryPackOrder(11)] public string LegacyHotfixVersion { get; set; } = "";
    [MemoryPackOrder(12)] public int Shard { get; set; } = -1;
}

[MemoryPackable(GenerateType.VersionTolerant)]
internal sealed partial class AffinityReply
{
    [MemoryPackOrder(0)] public bool Found { get; set; }
    [MemoryPackOrder(1)] public bool Applied { get; set; }
    [MemoryPackOrder(2)] public Guid Cluster { get; set; }
    [MemoryPackOrder(3)] public string Node { get; set; } = "";
    [MemoryPackOrder(4)] public Guid Incarnation { get; set; }
    [MemoryPackOrder(5)] public long Generation { get; set; }
    [MemoryPackOrder(6)] public IReadOnlyList<AffinityRow> Rows { get; set; } = Array.Empty<AffinityRow>();
    [MemoryPackOrder(7)] public bool Pending { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
internal sealed partial class AffinityRow
{
    [MemoryPackOrder(0)] public string Id { get; set; } = "";
    [MemoryPackOrder(1)] public Guid Cluster { get; set; }
    [MemoryPackOrder(2)] public string Node { get; set; } = "";
    [MemoryPackOrder(3)] public Guid Incarnation { get; set; }
    [MemoryPackOrder(4)] public long Generation { get; set; }
    [MemoryPackOrder(5)] public bool Pending { get; set; }
}
