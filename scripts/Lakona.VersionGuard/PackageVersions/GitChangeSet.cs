namespace Lakona.VersionGuard.PackageVersions;

internal sealed record GitChangeSet(string BaseCommit, RepositorySnapshot Candidate, IReadOnlyList<string> ChangedPaths);
