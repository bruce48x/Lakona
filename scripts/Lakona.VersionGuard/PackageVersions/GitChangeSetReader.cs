using System.Xml.Linq;

namespace Lakona.VersionGuard.PackageVersions;

// One invocation owns one candidate. Both consumers use the same project documents.
internal sealed class GitChangeSetReader
{
    private static readonly VersionGuardScope PackageScope = new(
        "src/Lakona.Tool/Lakona.Tool.csproj",
        "LAKONA_VERSION_GUARD_BASE",
        "LAKONA_VERSION_GUARD_HEAD",
        "Package version graph",
        IsPackageRelevantPath);

    private readonly GitRepositoryReader repository;
    private readonly Dictionary<string, RepositorySnapshot> snapshots = new(StringComparer.Ordinal);
    private readonly string head;
    private readonly string? baseline;

    public GitChangeSetReader(GitRepositoryReader repository, GuardRange range)
    {
        this.repository = repository;
        RequireUpgrade = range.Mode != GuardMode.Commits;
        head = repository.ResolveCommit(range.Head ?? "HEAD");
        Candidate = range.Mode switch
        {
            GuardMode.Staged => repository.Index(Snapshot(head)),
            GuardMode.Worktree => repository.WorkingTree(),
            GuardMode.Development when repository.IsDirty => repository.WorkingTree(),
            _ => Snapshot(head)
        };
        baseline = range.Mode == GuardMode.Staged
            ? head
            : range.Base is null ? null : repository.ResolveCommit(range.Base);
    }

    public RepositorySnapshot Candidate { get; }
    public bool RequireUpgrade { get; }

    public GitChangeSet Read(VersionGuardScope? scope = null)
    {
        var before = Snapshot(baseline ?? ResolveVersionAnchorBase(scope ?? PackageScope));
        var changed = Candidate.ChangedPathsFrom(before, repository)
            .Select(path => PackageProjectReader.NormalizePath(Path.Combine(repository.Root, path)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new GitChangeSet(before, Candidate, changed);
    }

    private RepositorySnapshot Snapshot(string commit)
    {
        if (!snapshots.TryGetValue(commit, out var snapshot))
            snapshots.Add(commit, snapshot = repository.ReadCommit(commit));
        return snapshot;
    }

    private string ResolveVersionAnchorBase(VersionGuardScope scope)
    {
        string? latestAnchorParent = null;
        foreach (var commit in repository.History(head, scope.ProjectPath))
        {
            var parent = repository.FirstParent(commit);
            if (parent is null)
                continue;

            var currentVersion = ReadVersion(Snapshot(commit), scope.ProjectPath);
            var parentVersion = ReadVersion(Snapshot(parent), scope.ProjectPath);
            if (string.IsNullOrWhiteSpace(currentVersion) || currentVersion == parentVersion)
                continue;

            // Git lists newer commits first. Only the latest and preceding anchors can define the range.
            if (latestAnchorParent is not null ||
                Candidate.ChangedPathsFrom(Snapshot(commit), repository).Any(scope.IsRelevantPath))
                return commit;

            latestAnchorParent = parent;
        }

        return latestAnchorParent ?? throw new InvalidOperationException(
            $"Could not resolve {scope.DisplayName} base from {scope.ProjectPath} version history. " +
            $"Set {scope.BaseEnvironmentVariable} and {scope.HeadEnvironmentVariable}.");
    }

    private static bool IsPackageRelevantPath(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) ||
        path is "Directory.Build.props" or "Directory.Build.targets" or "global.json" ||
        path.StartsWith("build/", StringComparison.OrdinalIgnoreCase) &&
        (path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) ||
         path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase));

    private static string? ReadVersion(RepositorySnapshot snapshot, string projectPath) =>
        snapshot.Projects.GetValueOrDefault(projectPath)?.Root?
            .Elements("PropertyGroup")
            .Elements("Version")
            .Select(element => element.Value.Trim())
            .FirstOrDefault(value => value.Length > 0);
}

internal sealed record VersionGuardScope(
    string ProjectPath,
    string BaseEnvironmentVariable,
    string HeadEnvironmentVariable,
    string DisplayName,
    Func<string, bool> IsRelevantPath);
