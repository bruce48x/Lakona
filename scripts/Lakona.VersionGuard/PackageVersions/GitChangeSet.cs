namespace Lakona.VersionGuard.PackageVersions;

internal sealed record GitChangeSet(RepositorySnapshot Baseline, RepositorySnapshot Candidate, IReadOnlyList<string> ChangedPaths);
