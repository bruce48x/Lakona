namespace Lakona.VersionGuard.PackageVersions;

internal static class PackageVersionGuard
{
    public static PackageVersionGuardResult Evaluate(
        IReadOnlyList<PackageProject> baseProjects,
        IReadOnlyList<PackageProject> headProjects,
        IReadOnlyCollection<string> changedPaths)
    {
        var baseByPath = baseProjects.ToDictionary(project => project.ProjectPath, StringComparer.Ordinal);
        var graph = PackageGraph.Create(headProjects);
        var required = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = new List<string>();
        var repositoryRoot = FindRepositoryRoot(headProjects);

        foreach (var project in headProjects)
        {
            var direct = HasDirectContentChange(project, changedPaths, repositoryRoot);
            if (direct || VersionChanged(project, baseByPath))
                required.Add(project.ProjectPath, project.ProjectPath);
            if (direct) roots.Add(project.ProjectPath);
        }

        // A previous version bump may satisfy this node while an input change
        // in the current comparison still has to reach its downstream consumers.
        foreach (var (path, root) in graph.PropagateFrom(roots))
            required.TryAdd(path, root);

        var failures = required.Keys
            .Select(path => graph[path])
            .Where(project => !VersionChanged(project, baseByPath))
            .Select(project => new PackageVersionFailure(project.PackageId, project.Version,
                graph.DescribeRequirement(project.ProjectPath, required[project.ProjectPath])))
            .OrderBy(failure => failure.PackageId, StringComparer.Ordinal)
            .ToArray();

        return new PackageVersionGuardResult(failures);
    }

    private static bool HasDirectContentChange(
        PackageProject project,
        IReadOnlyCollection<string> changedPaths,
        string repositoryRoot)
    {
        if (changedPaths.Any(path => IsRepositoryLevelBuildInput(path, repositoryRoot)))
            return true;

        if (HasPackedInputChange(project, changedPaths))
            return true;

        var directory = Path.GetDirectoryName(project.ProjectPath)!.Replace('\\', '/').TrimEnd('/') + "/";
        return changedPaths.Any(path => PackageProjectReader.NormalizePath(path).StartsWith(directory, StringComparison.Ordinal));
    }

    private static bool HasPackedInputChange(PackageProject project, IReadOnlyCollection<string> changedPaths)
    {
        return project.PackedInputPaths.Any(input =>
        {
            var projectInputDirectory = input.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(input)!.Replace('\\', '/').TrimEnd('/') + "/"
                : null;
            return changedPaths.Any(path =>
            {
                var normalizedPath = PackageProjectReader.NormalizePath(path);
                return string.Equals(normalizedPath, input, StringComparison.Ordinal) ||
                       projectInputDirectory is not null &&
                       normalizedPath.StartsWith(projectInputDirectory, StringComparison.Ordinal);
            });
        });
    }

    private static bool IsRepositoryLevelBuildInput(string path, string repositoryRoot)
    {
        var normalized = PackageProjectReader.NormalizePath(path);
        if (string.Equals(normalized, $"{repositoryRoot}/Directory.Build.props", StringComparison.Ordinal) ||
            string.Equals(normalized, $"{repositoryRoot}/Directory.Build.targets", StringComparison.Ordinal) ||
            string.Equals(normalized, $"{repositoryRoot}/global.json", StringComparison.Ordinal))
            return true;

        return normalized.StartsWith($"{repositoryRoot}/build/", StringComparison.OrdinalIgnoreCase) &&
               (normalized.EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith(".targets", StringComparison.OrdinalIgnoreCase));
    }

    private static string FindRepositoryRoot(IReadOnlyList<PackageProject> projects)
    {
        var projectPath = projects.FirstOrDefault()?.ProjectPath ??
                          throw new InvalidOperationException("Cannot resolve the repository root without package projects.");
        var markerIndex = projectPath.LastIndexOf("/src/", StringComparison.OrdinalIgnoreCase);
        return markerIndex >= 0
            ? projectPath[..markerIndex]
            : throw new InvalidOperationException($"Package project is not under the repository src directory: {projectPath}");
    }

    private static bool VersionChanged(PackageProject project, IReadOnlyDictionary<string, PackageProject> baseByPath)
    {
        return !baseByPath.TryGetValue(project.ProjectPath, out var baseProject) ||
               !string.Equals(baseProject.Version, project.Version, StringComparison.Ordinal);
    }
}
