namespace Lakona.VersionGuard.PackageVersions;

internal sealed record PackageVersionGuardResult(IReadOnlyList<PackageVersionFailure> Failures);

internal sealed record PackageVersionFailure(string PackageId, string CurrentVersion, string Reason);
