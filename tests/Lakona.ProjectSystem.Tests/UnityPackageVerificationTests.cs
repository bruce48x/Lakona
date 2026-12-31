using System.IO.Compression;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Execution;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed class UnityPackageVerificationTests : IDisposable
{
    private const string Core = "Lakona.Rpc.Core";
    private const string Generator = "MemoryPack.Generator";
    private const string WebSocket = "Lakona.Rpc.Transport.WebSocket";
    private const string Analyzer = "analyzers/dotnet/cs/Lakona.Rpc.Analyzers.dll";
    private const string MemoryPack = "analyzers/dotnet/cs/MemoryPack.Generator.dll";
    private const string Plugin = "unity/Plugins/WebGL/LakonaWebSocket.jslib";
    private const string Import = """
        labels:
        - RoslynAnalyzer
        PluginImporter:
          platformData:
          - first:
              Any:
            second:
              enabled: 0
        """;

    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("UnityImport.");
    private UnityPackage selected = null!;

    [Theory]
    [InlineData(Core, Analyzer)]
    [InlineData(Core, Analyzer + ".meta")]
    [InlineData(Generator, MemoryPack)]
    [InlineData(Generator, MemoryPack + ".meta")]
    [InlineData(WebSocket, "unity/UnityWsClient.cs")]
    [InlineData(WebSocket, "unity/UnityWebSocket.cs")]
    [InlineData(WebSocket, "unity/LakonaRpcPlayerLoop.cs")]
    [InlineData(WebSocket, "unity/Lakona.Rpc.Transport.WebSocket.Unity.asmdef")]
    [InlineData(WebSocket, Plugin)]
    [InlineData(WebSocket, Plugin + ".meta")]
    public void Missing_or_empty_required_assets_block_publication(string id, string asset)
    {
        var directory = CreatePackage(id);
        Verify(id);
        var path = Path.Combine(directory, asset);
        File.Delete(path);
        File.WriteAllText(Path.Combine(directory, Path.GetFileName(path)), "unrelated copy");
        var error = Assert.Throws<LakonaProjectCreationException>(() => Verify(id));
        Assert.Contains(Path.GetFileName(asset), error.Message);
        File.WriteAllBytes(path, []);
        Assert.Throws<LakonaProjectCreationException>(() => Verify(id));
    }

    [Theory]
    [InlineData("RoslynAnalyzer", "Unrelated")]
    [InlineData("enabled: 0", "enabled: 1")]
    public void Analyzers_must_be_labelled_and_excluded_from_player_assemblies(string match, string replacement)
    {
        var directory = CreatePackage(Core);
        File.WriteAllText(Path.Combine(directory, Analyzer + ".meta"), Import.Replace(match, replacement));
        Assert.Throws<LakonaProjectCreationException>(() => Verify(Core));
    }

    [Fact]
    public void A_stale_bridge_with_the_same_version_cannot_be_published()
    {
        var directory = CreatePackage(WebSocket);
        File.WriteAllText(Path.Combine(directory, "unity/UnityWsClient.cs"), "older implementation");
        Assert.Contains("UnityWsClient.cs", Assert.Throws<LakonaProjectCreationException>(() => Verify(WebSocket)).Message);
    }

    [Fact]
    public void An_enabled_minigame_import_does_not_replace_the_WebGL_import()
    {
        var directory = CreatePackage(WebSocket);
        var file = Path.Combine(directory, Plugin + ".meta");
        File.WriteAllText(file, File.ReadAllText(file).Replace("WebGL: WebGL", "Other: WebGL"));
        var error = Assert.Throws<LakonaProjectCreationException>(() => Verify(WebSocket));
        Assert.Contains("WebGL import", error.Message);
    }

    [Fact]
    public void Dependency_only_packages_do_not_require_binaries_or_unrelated_transport_assets()
    {
        CreatePackage("MemoryPack");
        Verify("MemoryPack");
    }

    private void Verify(string id) => UnityDependencyRestorer.VerifyPackages(
        $"<packages><package id=\"{id}\" version=\"1.0.0\" /></packages>", root.FullName, [selected]);

    internal static UnityPackage PackageWithRuntime(string id, string version, byte[] content)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry($"lib/netstandard2.1/{id}.dll").Open();
            stream.Write(content);
        }
        return new UnityPackage(id, version, buffer.ToArray());
    }

    private string CreatePackage(string id)
    {
        var directory = root.CreateSubdirectory(id + ".1.0.0").FullName;
        void Add(string path, string content = "asset")
        {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        Add(id + ".nuspec", $"<package><metadata><id>{id}</id><version>1.0.0</version></metadata></package>");
        if (id.StartsWith("Lakona.", StringComparison.Ordinal)) Add(id + ".dll");
        if (id is Core or Generator)
        {
            var file = id == Core ? Analyzer : MemoryPack;
            Add(file);
            Add(file + ".meta", Import);
        }
        if (id == WebSocket)
        {
            Add("unity/Lakona.Rpc.Transport.WebSocket.Unity.asmdef");
            Add("unity/UnityWebSocket.cs");
            Add("unity/UnityWsClient.cs");
            Add("unity/LakonaRpcPlayerLoop.cs");
            Add(Plugin);
            Add(Plugin + ".meta", """
                PluginImporter:
                  platformData:
                  - first:
                      WebGL: WebGL
                    second:
                      enabled: 1
                  - first:
                      WeixinMiniGame: WeixinMiniGame
                    second:
                      enabled: 1
                """);
        }
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(directory, file).Replace('\\', '/');
                zip.CreateEntryFromFile(file, name == id + ".dll" ? $"lib/netstandard2.1/{name}" : name);
            }
        }
        selected = new UnityPackage(id, "1.0.0", buffer.ToArray());
        return directory;
    }

    public void Dispose() => root.Delete(true);
}
