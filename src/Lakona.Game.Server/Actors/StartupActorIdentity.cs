using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Lakona.Game.Cluster;

namespace Lakona.Game.Server.Actors;

internal static class StartupActorIdentity
{
    private static readonly ConditionalWeakTable<Type, KeyContract> Contracts = new();

    public static ActorId CreateReplicaId(string actorName, NodeId node)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
        return ActorId.From($"{actorName}/@startup/{node.Value}");
    }

    public static ActorId CreateAffinityId<TKey>(string actorName, string policyHash, TKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var contract = Contracts.GetValue(typeof(TKey), KeyContract.For);
        var payload = contract.Encode(key);
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        return ActorId.From($"@startup-affinity/{actorName}/{policyHash}/{digest}");
    }

    public static string CreatePolicyHash(Type actorType, Type keyType)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(keyType);
        _ = Contracts.GetValue(keyType, KeyContract.For);
        return $"startup:v1:{actorType.FullName ?? actorType.Name}:{keyType.FullName ?? keyType.Name}";
    }

    // V1 hashes the default JSON bytes. Recognize only representations whose
    // bytes are a function of the scalar key alone. Rewriting any other shape
    // in place could split a live affinity across two owners.
    private sealed record KeyContract(Func<object, object?>? ReadValue)
    {
        internal static KeyContract For(Type type)
        {
            if (IsScalar(type)) return new(ReadValue: null);
            var info = JsonSerializerOptions.Default.GetTypeInfo(type);
            if (info.Kind == JsonTypeInfoKind.Object && info.PolymorphismOptions is null
                && info.NumberHandling is null
                && info.Properties.Where(p => p.Get is not null).ToArray() is [var property]
                && property is { Name: "Value", CustomConverter: null, NumberHandling: null, ShouldSerialize: null }
                && property.AttributeProvider is PropertyInfo { Name: "Value", GetMethod.IsPublic: true }
                && IsScalar(property.PropertyType))
                return new(property.Get);

            throw new InvalidOperationException(
                $"Startup Actor key '{type}' must be a scalar or serialize only a public scalar Value property. " +
                "An incompatible existing affinity requires an offline migration before changing its representation.");
        }

        internal byte[] Encode(object key)
        {
            var value = ReadValue is null ? key : ReadValue(key)
                ?? throw new ArgumentException("Startup Actor key Value cannot be null.", nameof(key));
            if (value is Enum enumeration) _ = Convert.ToUInt64(enumeration);
            return ReadValue is null
                ? JsonSerializer.SerializeToUtf8Bytes(value)
                : JsonSerializer.SerializeToUtf8Bytes(new { Value = value });
        }

        private static bool IsScalar(Type type) => type == typeof(Guid)
            || (type.GetCustomAttribute<JsonConverterAttribute>() is null && Type.GetTypeCode(type) is
                TypeCode.String or TypeCode.Boolean or TypeCode.Char or TypeCode.SByte or TypeCode.Byte
                or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64);
    }

    public static bool CanServe(ClusterMember? member, string actorName, string policyHash) =>
        member?.State == ClusterMemberState.Active && member.StartupActors.Any(startup =>
            string.Equals(startup.Actor, actorName, StringComparison.Ordinal)
            && string.Equals(startup.PolicyHash, policyHash, StringComparison.Ordinal));

    public static string NormalizeHotfixVersion(string? sourceVersion) =>
        string.IsNullOrWhiteSpace(sourceVersion) ? "hotfix" : sourceVersion;
}
