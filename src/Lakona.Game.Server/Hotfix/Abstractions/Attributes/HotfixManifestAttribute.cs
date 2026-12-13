using System.ComponentModel;

namespace Lakona.Game.Server.Hotfix.Abstractions;

// App declares its own marker. Each Hotfix carries a typed reference to that same marker.
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class HotfixApplicationAttribute(Type marker) : Attribute
{
    public Type Marker { get; } = marker;
}

// Compiler metadata. Reading a candidate's declarations must not instantiate its code.
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class HotfixManifestAttribute(int version, int entryCount, params Type[] modules) : Attribute
{
    public int Version { get; } = version;
    public int EntryCount { get; } = entryCount;
    public Type[] Modules { get; } = modules;
}

[EditorBrowsable(EditorBrowsableState.Never)]
public enum HotfixEntryKind
{
    Actor = 1, Rpc, Http, Timer, ActorStart, ActorStop, ConfigureActors, ConfigureServices,
    ComponentStart, ComponentStop, ComponentConfigureServices
}

[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HotfixEntryAttribute(
    Type module, HotfixEntryKind kind, string method, params Type[] parameterTypes) : Attribute
{
    public Type Module { get; } = module;
    public HotfixEntryKind Kind { get; } = kind;
    public string Method { get; } = method;
    public Type[] ParameterTypes { get; } = parameterTypes;
    public string? ActorKey { get; set; }
    public ulong ActorId { get; set; }
    public string? WireName { get; set; }
    public int RpcMethodId { get; set; }
}

[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HotfixLifecycleContractsAttribute(Type module, params Type[] contracts) : Attribute
{
    public Type Module { get; } = module;
    public Type[] Contracts { get; } = contracts;
}

[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class HotfixRequiredServiceAttribute(Type contract, Type callType) : Attribute
{
    public Type Contract { get; } = contract;
    public Type CallType { get; } = callType;
}
