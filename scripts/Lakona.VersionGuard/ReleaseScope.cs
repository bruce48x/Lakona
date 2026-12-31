using Lakona.VersionGuard.HubVersions;
using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard.ProjectSystemConsumers;

namespace Lakona.VersionGuard;

// The pipeline consumes only a decision. Literal Git paths never pass through shell text or line splitting.
internal static class ReleaseScope
{
    public static string Resolve(GitRepositoryReader repository, string before, string head)
    {
        var range = GuardRange.Commits(before, head);
        if (range.Mode != GuardMode.Commits)
            throw new ArgumentException("Publishing requires two committed revisions.");

        var baseline = repository.ReadCommit(repository.ResolveCommit(before));
        var candidate = repository.ReadCommit(repository.ResolveCommit(head));
        return Select(candidate.ChangedPathsFrom(baseline, repository), ProjectSystemReleaseInputs.Read(candidate));
    }

    internal static string Select(IEnumerable<string> paths, ProjectSystemReleaseInputs inputs)
    {
        var packages = false;
        foreach (var path in paths)
        {
            if (HubVersionGuard.IsReleaseInputPath(path) || inputs.Contains(path))
                return "all";
            if (path.StartsWith("src/", StringComparison.Ordinal))
                packages = true;
        }
        return packages ? "nuget" : "none";
    }
}
