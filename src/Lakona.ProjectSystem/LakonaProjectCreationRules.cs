namespace Lakona.ProjectSystem;

public static class LakonaProjectCreationRules
{
    // A new project is one portable directory entry. Client-only reservations
    // such as Shared and Server do not apply to the project itself.
    public static bool IsValidProjectName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.EndsWith('.') || name.Any(char.IsControl)
            || name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0)
            return false;

        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    public const LakonaTransport DefaultTransport = LakonaTransport.Kcp;
    public const LakonaSerializer DefaultSerializer = LakonaSerializer.MemoryPack;

    private static readonly IReadOnlyList<LakonaClientEngineVersion> UnityVersions =
        Array.AsReadOnly<LakonaClientEngineVersion>(
        [
        LakonaClientEngineVersion.Unity2022,
        LakonaClientEngineVersion.Unity60,
        LakonaClientEngineVersion.Unity63
        ]);

    private static readonly IReadOnlyList<LakonaClientEngineVersion> TuanjieVersions =
        Array.AsReadOnly<LakonaClientEngineVersion>(
        [
        LakonaClientEngineVersion.Tuanjie167
        ]);

    private static readonly IReadOnlyList<LakonaClientEngineVersion> GodotVersions =
        Array.AsReadOnly<LakonaClientEngineVersion>(
        [
        LakonaClientEngineVersion.Godot46
        ]);

    private static readonly IReadOnlyList<LakonaClientEngineVersion> NoVersions =
        Array.AsReadOnly<LakonaClientEngineVersion>([]);

    public static IReadOnlyList<LakonaClientEngineVersion> GetSupportedClientEngineVersions(
        LakonaClientEngine engine) => engine switch
    {
        LakonaClientEngine.Unity => UnityVersions,
        LakonaClientEngine.Tuanjie => TuanjieVersions,
        LakonaClientEngine.Godot => GodotVersions,
        LakonaClientEngine.Console or LakonaClientEngine.Web => NoVersions,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
    };

    public static LakonaClientEngineVersion? GetDefaultClientEngineVersion(
        LakonaClientEngine engine) => engine switch
    {
        LakonaClientEngine.Unity => LakonaClientEngineVersion.Unity2022,
        LakonaClientEngine.Tuanjie => LakonaClientEngineVersion.Tuanjie167,
        LakonaClientEngine.Godot => LakonaClientEngineVersion.Godot46,
        LakonaClientEngine.Console or LakonaClientEngine.Web => null,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
    };
}
