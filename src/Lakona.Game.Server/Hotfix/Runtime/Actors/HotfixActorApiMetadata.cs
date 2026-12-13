namespace Lakona.Game.Server.Hotfix;

public static class HotfixActorApiMetadata
{
    public static string CreateTypeIdentity(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var assemblyName = type.Assembly.GetName().Name ?? string.Empty;
        return $"{type.FullName ?? type.Name}, {assemblyName}";
    }

    public static ulong CreateMethodId(string methodKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(methodKey);

        return ActorContractIdentity.Id(methodKey);
    }
}
