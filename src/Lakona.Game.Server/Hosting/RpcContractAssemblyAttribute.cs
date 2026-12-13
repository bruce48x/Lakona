namespace Lakona.Game.Server.Hosting;

/// <summary>
/// Includes the RPC service interfaces from the assembly containing <paramref name="marker"/>
/// in this ServerApp. Declare once per shared contract assembly.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class RpcContractAssemblyAttribute(Type marker) : Attribute
{
    public Type Marker { get; } = marker;
}
