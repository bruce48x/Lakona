using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class UnityPackageTrackingRepositoryTests
{
    [Fact]
    public void OnlySampleNuGetCachesAreIgnored()
    {
        var rules = File.ReadAllLines(Path.Combine(FindRepositoryRoot(), ".gitignore"))
            .Where(line => line.Contains("Assets/Packages", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["/samples/*.Unity.*/Client/Assets/Packages/", "/samples/*.Unity.*/Client/Assets/Packages.meta"], rules);
    }

    [Fact]
    public void UnitySamplesUseCurrentPackagesAndSharedImporter()
    {
        var root = FindRepositoryRoot();
        var clients = Directory.GetDirectories(Path.Combine(root, "samples"), "*.Unity.*")
            .Select(sample => Path.Combine(sample, "Client")).ToArray();
        Assert.Equal(5, clients.Length);
        foreach (var client in clients)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(client, "Packages", "manifest.json")));
            var dependencies = manifest.RootElement.GetProperty("dependencies");
            Assert.Equal("file:../../../Common/UnityEditor", dependencies.GetProperty("com.lakona.samples.editor").GetString());
            Assert.False(File.Exists(Path.Combine(client, "Assets", "Editor", "LakonaGameNuGetPackageImportGuard.cs")));
            Assert.True(File.Exists(Path.Combine(client, "Assets", "NuGet.config")));
            var packages = XDocument.Load(Path.Combine(client, "Assets", "packages.config")).Root!.Elements("package")
                .ToDictionary(item => (string)item.Attribute("id")!, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("Lakona.Rpc.Client", packages.Keys);
            Assert.Contains("Lakona.Rpc.Core", packages.Keys);
            foreach (var (id, item) in packages)
            {
                Assert.Equal("netstandard2.1", (string?)item.Attribute("targetFramework"));
                if (!id.StartsWith("Lakona.", StringComparison.Ordinal)) continue;
                var project = XDocument.Load(Path.Combine(root, "src", id, $"{id}.csproj"));
                var version = project.Root!.Elements("PropertyGroup").Elements("Version").Single().Value;
                Assert.True((string?)item.Attribute("version") == version,
                    $"{client} needs {id} {version}. Run scripts/unity/restore-samples.ps1.");
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CONTRIBUTING.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not find the Lakona repository root.");
    }
}
