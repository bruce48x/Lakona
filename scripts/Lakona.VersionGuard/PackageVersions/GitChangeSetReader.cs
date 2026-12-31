using Lakona.VersionGuard.HubVersions;

namespace Lakona.VersionGuard.PackageVersions;

// One invocation owns one candidate. A staged or explicit range has a fixed
// baseline. Development checks group the projects by their own version commits.
internal sealed class GitChangeSetReader
{
    private readonly GitRepositoryReader repository;
    private readonly Dictionary<string, RepositorySnapshot> snapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GitChangeSet> comparisons = new(StringComparer.Ordinal);
    private readonly string head;
    private readonly string? baseline;
    private readonly Lazy<Dictionary<string, VersionBoundary>> boundaries;
    private readonly Lazy<Dictionary<string, HashSet<string>>> committedChanges;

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
        boundaries = new(() => ProjectVersionHistory.Resolve(repository, Snapshot(head),
            PackageProjectReader.Read(Candidate).Select(project => RelativePath(project.ProjectPath))
                .Append(HubVersionProjectReader.ProjectPath)));
        committedChanges = new(() => repository.ChangesSince(head,
            boundaries.Value.Values.Select(boundary => boundary.Commit).Append(head), Candidate.Files is null));
    }

    public RepositorySnapshot Candidate { get; }
    public bool RequireUpgrade { get; }

    // Every project has the same declared version in HEAD as at the
    // boundary that introduced that version. Its input range can be older.
    public RepositorySnapshot VersionBaseline => Snapshot(baseline ?? head);

    public GitChangeSet Read(string projectPath)
    {
        var commit = baseline ?? Boundary(projectPath)?.Commit ?? head;
        if (comparisons.TryGetValue(commit, out var existing))
            return existing;

        var paths = baseline is null
            ? committedChanges.Value[commit]
            : Candidate.ChangedPathsFrom(VersionBaseline, repository);
        var changed = paths
            .Select(path => PackageProjectReader.NormalizePath(Path.Combine(repository.Root, path)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return comparisons[commit] = new GitChangeSet(commit, Candidate, changed);
    }

    // When the candidate is still at its committed version, check the direction
    // of that bump too. A local edit must advance from the committed version.
    public string? PreviousVersion(string projectPath, string? committed, string candidate) =>
        baseline is null && committed == candidate ? Boundary(projectPath)?.PreviousVersion : committed;

    private VersionBoundary? Boundary(string path) =>
        boundaries.Value.GetValueOrDefault(RelativePath(path));

    private string RelativePath(string path) => Path.IsPathRooted(path)
        ? Path.GetRelativePath(repository.Root, path).Replace('\\', '/')
        : path;

    private RepositorySnapshot Snapshot(string commit)
    {
        if (!snapshots.TryGetValue(commit, out var snapshot))
            snapshots.Add(commit, snapshot = repository.ReadCommit(commit));
        return snapshot;
    }
}
