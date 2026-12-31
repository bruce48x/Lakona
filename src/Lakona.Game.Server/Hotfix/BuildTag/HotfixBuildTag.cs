using System.Reflection;

namespace Lakona.Game.Server.Hotfix.BuildTag;

public static class HotfixBuildTag
{
    public const string MetadataName = "LakonaBuildTag";

    public static string Get(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var tags = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attribute => attribute.Key == MetadataName).ToArray();
        if (tags.Length == 0) return string.Empty;
        if (tags.Length != 1 || tags[0].Value is not { Length: >= 1 and <= 64 } value ||
            !value.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException($"Invalid or duplicate LakonaBuildTag on {assembly.GetName().Name}.");
        return value;
    }
}
