using System.Xml.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class PackageOwnershipRepositoryTests
{
    [Theory]
    [InlineData("Lakona.Rpc.Server", "Lakona.Game.Cluster.Rpc.Tests")]
    [InlineData("Lakona.Hub.Installation", "Lakona.Hub.Tests")]
    public void Public_only_consumers_do_not_receive_internal_access(string provider, string consumer)
    {
        var path = Path.Combine(RepositoryRoot.Find(), "src", provider, $"{provider}.csproj");
        Assert.DoesNotContain(consumer, DeclaredFriends(XDocument.Load(path)), StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> DeclaredFriends(XDocument project) =>
        project.Descendants("InternalsVisibleTo")
            .Select(static element => (string?)element.Attribute("Include") ?? "")
            .Concat(project.Descendants("AssemblyAttribute")
                .Where(static element => (string?)element.Attribute("Include") is
                    "System.Runtime.CompilerServices.InternalsVisibleTo" or
                    "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                .Select(static element => (string?)element.Element("_Parameter1") ?? ""))
            .Select(static value => value.Split(',')[0].Trim());

    [Fact]
    public void Project_system_is_an_internal_module_without_package_identity()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.ProjectSystem",
            "Lakona.ProjectSystem.csproj");
        var project = XDocument.Load(projectPath);
        var properties = project
            .Descendants()
            .Where(static element => element.Parent?.Name.LocalName == "PropertyGroup")
            .ToDictionary(
                static element => element.Name.LocalName,
                static element => element.Value.Trim(),
                StringComparer.Ordinal);

        Assert.Equal("false", properties["IsPackable"], ignoreCase: true);
        Assert.DoesNotContain("PackageId", properties.Keys);
        Assert.DoesNotContain("Version", properties.Keys);
        Assert.DoesNotContain("PackageReadmeFile", properties.Keys);
        Assert.DoesNotContain(
            project.Descendants(),
            static element => string.Equals(
                (string?)element.Attribute("Pack"),
                "true",
                StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Project_system_grants_internal_access_only_to_its_own_tests()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.ProjectSystem",
            "Lakona.ProjectSystem.csproj");
        var friends = XDocument.Load(projectPath)
            .Descendants("InternalsVisibleTo")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .ToArray();

        Assert.Equal(["Lakona.ProjectSystem.Tests"], friends);

        var sourceRoot = Path.GetDirectoryName(projectPath)!;
        foreach (var sourcePath in Directory.EnumerateFiles(
                     sourceRoot,
                     "*.cs",
                     SearchOption.AllDirectories)
                     .Where(static path =>
                         !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                         !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.DoesNotContain(
                "Lakona.Tool.",
                File.ReadAllText(sourcePath),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Rpc_core_owns_the_bundled_rpc_analyzer_as_a_package_input()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Rpc.Core",
            "Lakona.Rpc.Core.csproj");
        var packageInputs = XDocument.Load(projectPath)
            .Descendants("PackageInputProject")
            .Select(static input => (string?)input.Attribute("Include"))
            .Where(static include => !string.IsNullOrWhiteSpace(include))
            .Select(static include =>
                Path.GetFileNameWithoutExtension(include!.Replace('\\', '/')))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("Lakona.Rpc.Analyzers", packageInputs);
    }

    [Fact]
    public void Rpc_core_does_not_name_friend_assemblies()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Rpc.Core",
            "Lakona.Rpc.Core.csproj");
        var project = XDocument.Load(projectPath);

        Assert.DoesNotContain(
            project.Descendants(),
            static element =>
                element.Name.LocalName == "InternalsVisibleTo" ||
                element.Name.LocalName == "AssemblyAttribute" &&
                string.Equals(
                    (string?)element.Attribute("Include"),
                    "System.Runtime.CompilerServices.InternalsVisibleTo",
                    StringComparison.Ordinal));
    }

    [Fact]
    public void Rpc_server_does_not_grant_friend_access_to_game_server()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Rpc.Server",
            "Lakona.Rpc.Server.csproj");
        var project = XDocument.Load(projectPath);

        Assert.DoesNotContain(
            project.Descendants("AssemblyAttribute"),
            static attribute =>
                string.Equals(
                    (string?)attribute.Attribute("Include"),
                    "System.Runtime.CompilerServices.InternalsVisibleTo",
                    StringComparison.Ordinal) &&
                attribute.Elements().Any(static parameter =>
                    parameter.Name.LocalName == "_Parameter1" &&
                    string.Equals(
                        parameter.Value.Trim(),
                        "Lakona.Game.Server",
                    StringComparison.Ordinal)));
    }

    [Fact]
    public void Hotfix_authoring_surface_is_compiled_into_game_server()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var oldProjectRoot = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Game.Server.Hotfix.Abstractions");
        var sourceRoot = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Game.Server",
            "Hotfix",
            "Abstractions");
        var sourceFiles = Directory.EnumerateFiles(
                sourceRoot,
                "*.cs",
                SearchOption.AllDirectories)
            .Where(static path =>
                !path.Contains(
                    $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase) &&
                !path.Contains(
                    $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
                    StringComparison.OrdinalIgnoreCase));

        Assert.False(Directory.Exists(oldProjectRoot));
        Assert.NotEmpty(sourceFiles);
        Assert.DoesNotContain(
            sourceFiles,
            static path => File.ReadAllText(path).Contains(
                "FriendOfAttribute",
                StringComparison.Ordinal));
    }

    [Fact]
    public void Game_server_declares_each_test_friend_once_in_its_project()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var projectPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Game.Server",
            "Lakona.Game.Server.csproj");
        var assemblyInfoPath = Path.Combine(
            repositoryRoot,
            "src",
            "Lakona.Game.Server",
            "Properties",
            "AssemblyInfo.cs");
        var friends = XDocument.Load(projectPath)
            .Descendants("InternalsVisibleTo")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .ToArray();

        Assert.False(File.Exists(assemblyInfoPath));
        Assert.Equal(friends.Length, friends.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            [
                "Lakona.Game.Cluster.Rpc.Tests",
                "Lakona.Game.Cluster.Tests",
                "Lakona.Game.Server.Hotfix.Tests",
                "Lakona.Game.Server.Tests",
                "Lakona.Samples.Agar.Tests",
                // CLI integration tests exercise the production management HTTP mapping.
                "Lakona.Tool.Tests"
            ],
            friends.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Each_product_friend_has_one_test_project_and_no_other_consumer()
    {
        var root = RepositoryRoot.Find();
        var projects = new[] { "src", "tests", "samples", "benchmarks" }
            .SelectMany(folder => SourceFiles(Path.Combine(root, folder), "*.csproj"))
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'),
                             Project: XDocument.Load(path)))
            .ToArray();
        var consumers = projects.ToLookup(
            item => item.Project.Descendants("AssemblyName").LastOrDefault()?.Value.Trim()
                ?? Path.GetFileNameWithoutExtension(item.Path),
            StringComparer.OrdinalIgnoreCase);

        var grants = projects.Where(item => item.Path.StartsWith("src/", StringComparison.Ordinal))
            .SelectMany(item => DeclaredFriends(item.Project))
            .Concat(SourceFiles(Path.Combine(root, "src"), "AssemblyInfo.cs")
                .SelectMany(path => DeclaredSourceFriends(File.ReadAllText(path))))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var violations = new List<string>();
        foreach (var grant in grants)
        {
            var matches = consumers[grant].ToArray();
            if (matches.Length != 1 || !matches[0].Path.Split('/').Contains("tests") ||
                !grant.EndsWith(".Tests", StringComparison.Ordinal))
            {
                violations.Add($"{grant} -> [{string.Join(", ", matches.Select(match => match.Path))}]");
            }
        }

        Assert.Empty(violations);
    }

    private static IEnumerable<string> SourceFiles(string directory, string pattern)
    {
        foreach (var file in Directory.EnumerateFiles(directory, pattern))
            yield return file;
        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (Path.GetFileName(child) is "bin" or "obj" or "Library" or "Temp" or "node_modules" or "artifacts" or ".tmp" or ".godot")
                continue;
            foreach (var file in SourceFiles(child, pattern))
                yield return file;
        }
    }

    private static IEnumerable<string> DeclaredSourceFriends(string source) =>
        Regex.Matches(source, """\bInternalsVisibleTo(?:Attribute)?\s*\(\s*"([^",]+)""",
                RegexOptions.CultureInvariant)
            .Select(static match => match.Groups[1].Value.Trim());
}
