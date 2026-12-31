using System.Security.Cryptography;
using System.Text.Json;
using Lakona.Game.Cluster;

namespace Lakona.Game.Server.Actors;

internal static class StartupActorIdentity
{
    public static ActorId CreateReplicaId(string actorName, NodeId node)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
        return ActorId.From($"{actorName}/@startup/{node.Value}");
    }

    public static ActorId CreateAffinityId<TKey>(string actorName, string policyHash, TKey key)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(key);
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        return ActorId.From($"@startup-affinity/{actorName}/{policyHash}/{digest}");
    }

    public static string CreatePolicyHash(Type actorType, Type keyType)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(keyType);
        return $"startup:v1:{actorType.FullName ?? actorType.Name}:{keyType.FullName ?? keyType.Name}";
    }

    public static bool CanServe(ClusterMember? member, string actorName, string policyHash) =>
        member?.State == ClusterMemberState.Active && member.StartupActors.Any(startup =>
            string.Equals(startup.Actor, actorName, StringComparison.Ordinal)
            && string.Equals(startup.PolicyHash, policyHash, StringComparison.Ordinal));

    public static string NormalizeHotfixVersion(string? sourceVersion) =>
        string.IsNullOrWhiteSpace(sourceVersion) ? "hotfix" : sourceVersion;
}
