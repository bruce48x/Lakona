namespace Lakona.ProjectSystem.Generation.Execution;

// NuGetForUnity may flatten runtime libraries. Analyzers and Unity platform files
// must keep their import paths, even when the same filename exists elsewhere.
internal static class UnityPackageAssets
{
    private const string Bridge = "unity/";
    private const string Plugin = Bridge + "Plugins/WebGL/LakonaWebSocket.jslib";

    internal static void Verify(string directory, string id)
    {
        if (id.StartsWith("Lakona.", StringComparison.OrdinalIgnoreCase) ||
            id is "Kcp" or "MemoryPack.Core" or "System.Threading.Channels")
        {
            var assemblies = Directory.EnumerateFiles(directory, $"{id}.dll", SearchOption.AllDirectories).Take(2).ToArray();
            if (assemblies.Length != 1 || new FileInfo(assemblies[0]).Length == 0)
                throw new LakonaProjectCreationException($"Expected one nonempty runtime assembly {id}.dll in '{directory}'.");
        }

        switch (id)
        {
            case "Lakona.Rpc.Core":
                VerifyAnalyzer(directory, "Lakona.Rpc.Analyzers");
                break;
            case "MemoryPack.Generator":
                VerifyAnalyzer(directory, id);
                break;
            case "Lakona.Rpc.Transport.WebSocket":
                Require(directory, Bridge + "Lakona.Rpc.Transport.WebSocket.Unity.asmdef");
                Require(directory, Bridge + "LakonaRpcPlayerLoop.cs");
                Require(directory, Bridge + "UnityWebSocket.cs");
                Require(directory, Bridge + "UnityWsClient.cs");
                Require(directory, Plugin);
                VerifyPlugin(Require(directory, Plugin + ".meta"));
                break;
        }
    }

    private static void VerifyPlugin(string metadata)
    {
        // Other platforms can also be enabled. Check the two Unity bridge targets individually.
        var lines = File.ReadAllLines(metadata).Select(line => line.Trim()).ToArray();
        foreach (var platform in new[] { "WebGL", "WeixinMiniGame" })
        {
            var entry = Array.IndexOf(lines, $"{platform}: {platform}");
            if (entry < 0 || !lines.Skip(entry + 1).TakeWhile(line => line != "- first:").Contains("enabled: 1"))
                throw new LakonaProjectCreationException($"Expected {platform} import enabled in '{metadata}'.");
        }
    }

    private static void VerifyAnalyzer(string directory, string name)
    {
        var path = $"analyzers/dotnet/cs/{name}.dll";
        Require(directory, path);
        var metadata = Require(directory, path + ".meta");
        // The CLI writes a minimal importer. The editor adds GUIDs, labels and platform settings.
        var lines = File.ReadAllLines(metadata).Select(line => line.Trim()).ToArray();
        if (!lines.Contains("- RoslynAnalyzer") || !lines.Contains("PluginImporter:") ||
            !lines.Contains("enabled: 0") || lines.Any(line => line.StartsWith("enabled:", StringComparison.Ordinal) && line != "enabled: 0"))
            throw new LakonaProjectCreationException(
                $"Expected a RoslynAnalyzer excluded from player assemblies in '{metadata}'.");
    }

    private static string Require(string directory, string relative)
    {
        var file = new FileInfo(Path.Combine(directory, relative));
        if (!file.Exists || file.Length == 0)
            throw new LakonaProjectCreationException($"Missing or empty Unity asset '{file.FullName}'.");
        return file.FullName;
    }
}
