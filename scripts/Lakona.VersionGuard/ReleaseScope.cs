using Lakona.VersionGuard.HubVersions;
using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard.ProjectSystemConsumers;

namespace Lakona.VersionGuard;

// The pipeline consumes only a decision. Literal Git paths never pass through shell text or line splitting.
internal static class ReleaseScope
{
    public static string Resolve(GitRepositoryReader repository, string before, string head)
    {
        var candidate = repository.ReadCommit(ResolveRevision(repository, head, "head"));
        IEnumerable<string> changes;
        if (before.Length == candidate.Name.Length && before.All(c => c == '0'))
        {
            // A missing parent in a shallow checkout is not proof of an initial commit.
            if (repository.IsShallow || repository.FirstParent(candidate.Name) != null)
                throw MissingRevision("base", before);
            changes = candidate.Files!.Keys;
        }
        else
        {
            var baseline = repository.ReadCommit(ResolveRevision(repository, before, "base"));
            ValidateUpgrade(baseline, candidate);
            changes = candidate.ChangedPathsFrom(baseline, repository);
        }
        return Select(changes, ProjectSystemReleaseInputs.Read(candidate));
    }

    private static void ValidateUpgrade(RepositorySnapshot baseline, RepositorySnapshot candidate)
    {
        var errors = ReleaseUpgradePolicy.Packages(
            PackageProjectReader.Read(baseline), PackageProjectReader.Read(candidate)).ToList();
        if (baseline.Projects.ContainsKey(HubVersionProjectReader.ProjectPath) &&
            ReleaseUpgradePolicy.Check("Lakona.Hub", HubVersionProjectReader.Read(baseline),
                HubVersionProjectReader.Read(candidate)) is { } message)
            errors.Add(message);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
    }

    private static string ResolveRevision(GitRepositoryReader repository, string revision, string role)
    {
        if (revision.Length is not (40 or 64) || !revision.All(char.IsAsciiHexDigit))
            throw MissingRevision(role, revision);
        try { return repository.ResolveCommit(revision); }
        catch (InvalidOperationException error) { throw MissingRevision(role, revision, error); }
    }

    private static InvalidDataException MissingRevision(string role, string revision, Exception? cause = null) =>
        new($"Cannot resolve the push {role} '{revision}'. Fetch the full push range and retry, " +
            "or review the changes before dispatching a release from main.", cause);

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
