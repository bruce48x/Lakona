using System.Xml.Linq;

namespace Lakona.VersionGuard.PackageVersions;

internal readonly record struct GitFile(string Mode, string Id);

internal sealed class RepositorySnapshot(
    string root,
    string name,
    IReadOnlyDictionary<string, GitFile>? files,
    Func<IReadOnlyDictionary<string, XDocument>> loadProjects)
{
    private readonly Lazy<IReadOnlyDictionary<string, XDocument>> projects = new(loadProjects);

    public string Root { get; } = root;
    public string Name { get; } = name;
    public IReadOnlyDictionary<string, GitFile>? Files { get; } = files;
    public IReadOnlyDictionary<string, XDocument> Projects => projects.Value;

    public static RepositorySnapshot WorkingTree(string root, IReadOnlyDictionary<string, XDocument> projects) =>
        new(root, "WORKTREE", null, () => projects);

    public static bool IsProject(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    public XDocument RequireProject(string path) =>
        Projects.TryGetValue(path, out var document)
            ? document
            : throw new InvalidDataException($"Missing project {path} in {Name}.");

    public IEnumerable<string> ChangedPathsFrom(RepositorySnapshot baseline, GitRepositoryReader repository)
    {
        if (Files is null)
            return repository.WorkingTreeChanges(baseline.Name);

        var before = baseline.Files ?? throw new InvalidOperationException("Expected a committed baseline.");
        return before.Keys.Union(Files.Keys, StringComparer.Ordinal)
            .Where(path => !before.TryGetValue(path, out var previous) ||
                           !Files.TryGetValue(path, out var current) || previous != current);
    }
}
