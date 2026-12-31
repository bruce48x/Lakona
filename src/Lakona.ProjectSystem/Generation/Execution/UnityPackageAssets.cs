using System.IO.Compression;
using System.Security.Cryptography;
using Lakona.ProjectSystem.Generation.Domain;

namespace Lakona.ProjectSystem.Generation.Execution;

// NuGetForUnity may flatten runtime libraries. Analyzers and Unity platform files
// must keep their import paths, even when the same filename exists elsewhere.
internal sealed class UnityPackageAssets(string directory, ZipArchive archive)
{
    private const string Bridge = "unity/";
    private const string Plugin = Bridge + "Plugins/WebGL/LakonaWebSocket.jslib";

    internal static void Verify(string directory, UnityPackage package)
    {
        using var archive = new ZipArchive(package.OpenArchive(), ZipArchiveMode.Read);
        new UnityPackageAssets(directory, archive).Verify(package.Id);
    }

    private void Verify(string id)
    {
        var isLakona = id.StartsWith("Lakona.", StringComparison.OrdinalIgnoreCase);
        if (isLakona || id is "Kcp" or "MemoryPack.Core" or "System.Threading.Channels")
        {
            var assemblies = Directory.EnumerateFiles(directory, $"{id}.dll", SearchOption.AllDirectories).Take(2).ToArray();
            if (assemblies.Length != 1 || new FileInfo(assemblies[0]).Length == 0)
                throw new LakonaProjectCreationException($"Expected one nonempty runtime assembly {id}.dll in '{directory}'.");
            if (isLakona)
                VerifyContent($"lib/netstandard2.1/{id}.dll", assemblies[0]);
        }

        switch (id)
        {
            case "Lakona.Rpc.Core":
                VerifyAnalyzer("Lakona.Rpc.Analyzers");
                break;
            case "MemoryPack.Generator":
                VerifyAnalyzer(id);
                break;
            case "Lakona.Rpc.Transport.WebSocket":
                VerifyContent(Bridge + "Lakona.Rpc.Transport.WebSocket.Unity.asmdef");
                VerifyContent(Bridge + "LakonaRpcPlayerLoop.cs");
                VerifyContent(Bridge + "UnityWebSocket.cs");
                VerifyContent(Bridge + "UnityWsClient.cs");
                VerifyContent(Plugin);
                VerifyPlugin(Require(Plugin + ".meta"));
                break;
        }
    }

    private void VerifyContent(string entry, string? installedPath = null)
    {
        var path = installedPath ?? Require(entry);
        using var installed = File.OpenRead(path);
        using var selected = archive.GetEntry(entry)?.Open();
        if (selected == null || !SHA256.HashData(installed).AsSpan().SequenceEqual(SHA256.HashData(selected)))
            throw new LakonaProjectCreationException($"Unity asset '{path}' differs from '{entry}' in the selected package.");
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

    private void VerifyAnalyzer(string name)
    {
        var path = $"analyzers/dotnet/cs/{name}.dll";
        VerifyContent(path);
        var metadata = Require(path + ".meta");
        // The CLI writes a minimal importer. The editor adds GUIDs, labels and platform settings.
        var lines = File.ReadAllLines(metadata).Select(line => line.Trim()).ToArray();
        if (!lines.Contains("- RoslynAnalyzer") || !lines.Contains("PluginImporter:") ||
            !lines.Contains("enabled: 0") || lines.Any(line => line.StartsWith("enabled:", StringComparison.Ordinal) && line != "enabled: 0"))
            throw new LakonaProjectCreationException(
                $"Expected a RoslynAnalyzer excluded from player assemblies in '{metadata}'.");
    }

    private string Require(string relative)
    {
        var file = new FileInfo(Path.Combine(directory, relative));
        if (!file.Exists || file.Length == 0)
            throw new LakonaProjectCreationException($"Missing or empty Unity asset '{file.FullName}'.");
        return file.FullName;
    }
}
