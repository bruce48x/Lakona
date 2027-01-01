namespace Lakona.Game.Server.Guardrails.Rules;

internal static class NodeIdentityRule
{
    internal static IEnumerable<LakonaGameDiagnostic> Validate(string nodeId, string? clusterNodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId) || (clusterNodeId is not null && string.IsNullOrWhiteSpace(clusterNodeId)))
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10001",
                LakonaGameDiagnosticSeverity.Error,
                "Node id is required.",
                "Set Lakona:Node:Id to a stable node id.");
            yield break;
        }
        if (clusterNodeId is not null && !StringComparer.Ordinal.Equals(nodeId, clusterNodeId))
        {
            yield return new LakonaGameDiagnostic(
                "LAKONA10002",
                LakonaGameDiagnosticSeverity.Error,
                "Lakona:Node:Id and Lakona:Cluster:NodeId must identify the same node.",
                "Remove the legacy Lakona:Cluster:NodeId alias or set both values identically.");
        }
    }
}
