namespace Lakona.VersionGuard.PackageVersions;

internal sealed record VersionBoundary(string Commit, string? PreviousVersion);

internal static class ProjectVersionHistory
{
    // Read the previous blobs for all still-unresolved projects in one batch.
    // Revisit only projects whose most recent edits kept the same version.
    public static Dictionary<string, VersionBoundary> Resolve(
        GitRepositoryReader repository, RepositorySnapshot head, IEnumerable<string> paths)
    {
        var result = new Dictionary<string, VersionBoundary>(StringComparer.Ordinal);
        var pending = paths.Where(head.Projects.ContainsKey).ToHashSet(StringComparer.Ordinal);
        if (pending.Count == 0) return result;
        if (repository.IsShallow)
            throw new InvalidOperationException("Version boundaries require full history or an explicit base and head.");

        var history = repository.ProjectEdits(head.Name, pending)
            .GroupBy(edit => edit.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<GitEdit>(group), StringComparer.Ordinal);
        while (pending.Count != 0)
        {
            var edits = pending.Select(path =>
                history.TryGetValue(path, out var changes) && changes.TryDequeue(out var edit)
                    ? edit
                    : throw new InvalidOperationException($"Cannot find the version boundary for {path}.")).ToArray();
            var previous = repository.ReadProjects(edits.Where(edit => edit.Before.HasValue)
                .ToDictionary(edit => edit.Path, edit => edit.Before!.Value, StringComparer.Ordinal));
            foreach (var edit in edits)
            {
                var version = PackageProjectReader.ReadProperty(head.RequireProject(edit.Path), "Version");
                var prior = previous.TryGetValue(edit.Path, out var project)
                    ? PackageProjectReader.ReadProperty(project, "Version")
                    : null;
                if (edit.Before.HasValue && version == prior)
                    continue;

                pending.Remove(edit.Path);
                result.Add(edit.Path, new VersionBoundary(edit.Commit, prior));
            }
        }
        return result;
    }
}
