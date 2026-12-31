using System.IO.Compression;
using System.Xml.Linq;
using Lakona.ProjectSystem.Generation.Execution;
using Lakona.ProjectSystem.Generation.Planning;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed class UnityPackageSourceTests
{
    [Fact]
    public void Only_the_staged_config_disables_NuGetForUnity_cache_reads()
    {
        var root = Directory.CreateTempSubdirectory("UnityStage.");
        try
        {
            var path = Path.Combine(root.CreateSubdirectory("Assets").FullName, "NuGet.config");
            File.WriteAllText(path, """
                <configuration>
                  <packageSources><add key="user" value="original" /></packageSources>
                  <config>
                    <add key="slimRestore" value="true" />
                    <add key="installFromCache" value="true" />
                  </config>
                </configuration>
                """);
            UnityDependencyRestorer.StageResolvedPackages(root.FullName, []);
            var config = XDocument.Load(path).Root!;
            var source = Assert.Single(config.Element("packageSources")!.Elements("add"));
            Assert.Equal(Path.Combine(root.FullName, "feed"), (string?)source.Attribute("value"));
            var settings = config.Element("config")!.Elements("add").ToDictionary(
                element => element.Attribute("key")!.Value, element => element.Attribute("value")!.Value,
                StringComparer.OrdinalIgnoreCase);
            Assert.Equal("false", settings["InstallFromCache"]);
            Assert.Equal("true", settings["slimRestore"]);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task Only_the_selected_build_can_supply_Lakona_packages_including_transitive_references()
    {
        var root = Directory.CreateTempSubdirectory("UnitySources.");
        try
        {
            var candidates = root.CreateSubdirectory("local");
            var dependencies = root.CreateSubdirectory("dependencies");
            const string parent = "Lakona.Unity.Fixture";
            const string child = "Lakona.Unity.Transitive";
            const string dependency = "Unity.ThirdParty";
            var token = TestContext.Current.CancellationToken;
            var references = new[] { new PackageReferenceSpec(parent, "1.0.0") };

            WritePackage(candidates, parent, "root", child, dependency);
            WritePackage(dependencies, dependency, "third-party");
            WritePackage(dependencies, child, "not a candidate");
            var first = WritePackage(candidates, child, "first build");

            var previous = await UnityPackageResolver.ResolveAsync(
                references, [dependencies.FullName], "dotnet", token, candidates.FullName);
            var second = WritePackage(candidates, child, "rebuilt at the same version");
            var current = await UnityPackageResolver.ResolveAsync(
                references, [dependencies.FullName], "dotnet", token, candidates.FullName);
            File.Delete(Path.Combine(candidates.FullName, child + ".1.0.0.nupkg"));

            Assert.Equal(3, current.Count);
            Assert.NotEqual(first, second);
            var stage = root.CreateSubdirectory("stage");
            previous.Single(p => p.Id == child).Stage(stage.FullName);
            Assert.Equal(first, File.ReadAllBytes(Path.Combine(stage.FullName, child + ".1.0.0.nupkg")));
            using var selected = current.Single(p => p.Id == child).OpenArchive();
            using var content = new MemoryStream();
            selected.CopyTo(content);
            Assert.Equal(second, content.ToArray());

            var error = await Assert.ThrowsAsync<LakonaProjectCreationException>(() =>
                UnityPackageResolver.ResolveAsync(references, [dependencies.FullName], "dotnet", token, candidates.FullName));
            Assert.Contains(child, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static byte[] WritePackage(DirectoryInfo source, string id, string content, params string[] dependencies)
    {
        var path = Path.Combine(source.FullName, id + ".1.0.0.nupkg");
        using (var stream = File.Create(path))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(id + ".nuspec").Open()))
            {
                writer.Write($"<package><metadata><id>{id}</id><version>1.0.0</version>" +
                    "<authors>fixture</authors><description>source fixture</description><dependencies>");
                foreach (var dependency in dependencies)
                    writer.Write($"<dependency id=\"{dependency}\" version=\"[1.0.0]\" />");
                writer.Write("</dependencies></metadata></package>");
            }
            using var payload = new StreamWriter(zip.CreateEntry("content/source.txt").Open());
            payload.Write(content);
        }
        return File.ReadAllBytes(path);
    }
}
