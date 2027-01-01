using System.Text.Json;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.ProcessTests.App;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Http;

namespace Lakona.Game.ProcessTests.Hotfix;

[LakonaHttpService("process-probe")]
public sealed class ProbeHttpService(
    ActorAccess actors, IActorDirectory directory, IClusterMembership membership,
    IMembershipTable table, LocalActorNodeIdentity local)
{
    [LakonaHttpEndpoint("POST", "/probe/{action}")]
    public async ValueTask<LakonaHttpResponse> HandleAsync(LakonaHttpCall call)
    {
        using var body = JsonDocument.Parse(call.Request.RawBody);
        var json = body.RootElement;
        var action = call.Request.RouteValues["action"];
        var key = new ProbeId(json.TryGetProperty("key", out var value) ? value.GetString()! : "handoff");
        var actor = ActorIdentity.Create<ProbeActor, ProbeId>(key);
        var token = call.CancellationToken;
        switch (action)
        {
            case "view":
                var snapshot = membership.Current;
                return LakonaHttpResponse.Json(new
                {
                    Node = local.NodeId.Value, Pid = Environment.ProcessId,
                    Incarnation = local.Reference!.Incarnation.Value.ToString("N"),
                    Cluster = snapshot.Cluster.Value,
                    View = snapshot.View.Value,
                    Active = snapshot.Members.Where(member => member.State == ClusterMemberState.Active)
                        .Select(member => new
                        {
                            Node = member.Reference.Node.Value,
                            Incarnation = member.Reference.Incarnation.Value.ToString("N"),
                            ProbeHost = ProbeHost(member.ActorHosts)
                        }).ToArray()
                });
            case "table":
                var committed = await table.ReadOrCreateAsync(token);
                return LakonaHttpResponse.Json(new
                {
                    Cluster = committed.Cluster.Value,
                    View = committed.Version.Value,
                    Table = committed.Entries.Select(entry => new
                    {
                        Node = entry.Reference.Node.Value,
                        Incarnation = entry.Reference.Incarnation.Value.ToString("N"), Status = entry.Status.ToString(),
                        ProbeHost = ProbeHost(entry.ActorHosts)
                    }).ToArray()
                });
            case "ensure":
                await actors.Place<ProbeActor>(key).EnsureAsync(token);
                return LakonaHttpResponse.Json(Describe(await directory.ResolveAsync(actor, token)));
            case "lookup":
                // Always consult the authority, never the route cache.
                return LakonaHttpResponse.Json(Describe(await directory.ResolveAsync(actor, token)));
            case "release":
                var claim = json.GetProperty("claim");
                var owner = new NodeReference(
                    new ClusterIncarnationId(claim.GetProperty("Cluster").GetGuid()),
                    new NodeId(claim.GetProperty("Node").GetString()!),
                    new NodeIncarnationId(Guid.ParseExact(claim.GetProperty("Incarnation").GetString()!, "N")));
                var expected = new ActorActivationId(Guid.ParseExact(claim.GetProperty("Activation").GetString()!, "N"));
                return LakonaHttpResponse.Json(new { Released = await directory.ReleaseClaimAsync(actor, owner, expected, token) });
            case "call":
                try
                {
                    return LakonaHttpResponse.Json(await actors.Route<ProbeActor>(key).CallAsync(
                        static behavior => behavior.ExecuteAsync,
                        new ProbeRequest
                        {
                            RequestId = json.GetProperty("requestId").GetString()!,
                            Hold = json.TryGetProperty("hold", out var hold) && hold.GetBoolean()
                        }, token));
                }
                catch (ActorCallException error)
                {
                    return LakonaHttpResponse.Json(new { Error = error.GetType().Name, error.Message }, 503);
                }
            default:
                return LakonaHttpResponse.Text("Unknown probe action", 404);
        }

        static NodeActorHostDescriptor? ProbeHost(IReadOnlyList<NodeActorHostDescriptor> hosts) =>
            hosts.SingleOrDefault(host => host.Actor == ActorNameConventions.Resolve(typeof(ProbeActor)));

        static object? Describe(ActorDirectoryRecord? record) => record is null ? null : new
        {
            Actor = record.ActorId.Value, Cluster = record.OwnerReference.Cluster.Value, Node = record.Node.Value,
            Incarnation = record.OwnerReference.Incarnation.Value.ToString("N"),
            Activation = record.ActivationId.ToString()
        };
    }
}
