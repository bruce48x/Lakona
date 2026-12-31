using System.Xml.Linq;

namespace Lakona.VersionGuard.PackageVersions;

internal static class PackageProjectReader
{
    public static IReadOnlyList<PackageProject> Read(RepositorySnapshot snapshot)
    {
        var projects = new List<PackageProject>();
        foreach (var (relativePath, document) in snapshot.Projects.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var projectPath = Path.Combine(snapshot.Root, relativePath);
            var packageId = ReadProperty(document, "PackageId");
            var version = ReadProperty(document, "Version");
            var isPackable = ReadProperty(document, "IsPackable");
            if (string.IsNullOrWhiteSpace(packageId) ||
                string.IsNullOrWhiteSpace(version) ||
                string.Equals(isPackable, "false", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            projects.Add(new PackageProject(
                NormalizePath(projectPath),
                packageId,
                version,
                ReadProjectReferences(projectPath, document),
                ReadVersionSourceReferences(projectPath, document),
                ReadPackedInputPaths(projectPath, document)));
        }

        return projects;
    }

    internal static string? ReadProperty(XDocument document, string name)
    {
        return document.Root?
            .Elements("PropertyGroup")
            .Elements(name)
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);
    }

    private static IReadOnlyList<string> ReadProjectReferences(string projectPath, XDocument document)
    {
        return document.Root?
            .Elements("ItemGroup")
            .Elements("ProjectReference")
            .Where(element => !IsSuppressedProjectReference(element))
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => ResolveMsBuildPath(Path.GetDirectoryName(projectPath)!, value!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
    }

    private static bool IsSuppressedProjectReference(XElement element)
    {
        return string.Equals(element.Attribute("ReferenceOutputAssembly")?.Value, "false", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(element.Attribute("PrivateAssets")?.Value, "all", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ReadPackedInputPaths(string projectPath, XDocument document)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var itemNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Compile",
            "None",
            "Content",
            "EmbeddedResource"
        };

        var packedFiles = document.Root?
            .Elements("ItemGroup")
            .Elements()
            .Where(element => itemNames.Contains(element.Name.LocalName))
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => ResolveMsBuildPath(projectDirectory, value!))
            .ToArray() ?? [];
        var inputProjects = document.Root?
            .Elements("ItemGroup")
            .Elements("PackageInputProject")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => ResolveMsBuildPath(projectDirectory, value!))
            .ToArray() ?? [];

        return packedFiles
            .Concat(inputProjects)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> ReadVersionSourceReferences(string projectPath, XDocument document)
    {
        return document.Root?
            .Descendants("XmlPeek")
            .Where(element => string.Equals(element.Attribute("Query")?.Value, "/Project/PropertyGroup/Version/text()", StringComparison.Ordinal))
            .Select(element => element.Attribute("XmlInputPath")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value) && value!.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(value => ResolveMsBuildProjectDirectory(projectPath, value!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
    }

    private static string ResolveMsBuildProjectDirectory(string projectPath, string value)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        return ResolveMsBuildPath(projectDirectory, value);
    }

    private static string ResolveMsBuildPath(string projectDirectory, string value)
    {
        var expanded = value
            .Replace("$(MSBuildProjectDirectory)", projectDirectory, StringComparison.OrdinalIgnoreCase)
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        return NormalizePath(Path.GetFullPath(Path.Combine(projectDirectory, expanded)));
    }

    internal static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
    }
}
