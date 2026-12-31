using Lakona.VersionGuard.PackageVersions;
using NuGet.Versioning;

namespace Lakona.VersionGuard;

// The dependency graph decides what must change. Publication order is a separate
// check so an explicit historical comparison can still run in either direction.
internal static class ReleaseUpgradePolicy
{
    public static IEnumerable<string> Packages(
        IReadOnlyList<PackageProject> baseline, IReadOnlyList<PackageProject> candidate)
    {
        var previous = baseline.ToDictionary(package => package.PackageId, StringComparer.OrdinalIgnoreCase);
        foreach (var package in candidate)
        {
            var prior = previous.GetValueOrDefault(package.PackageId)?.Version;
            if (Check(package.PackageId, prior, package.Version) is { } message)
                yield return message;
        }
    }

    public static string? Check(string name, string? previous, string version)
    {
        if (previous == version) return null; // Required bumps are already checked by the graph.
        if (!NuGetVersion.TryParse(version, out var candidate))
            return $"Invalid {name} version '{version}'.";
        if (previous == null) return null;
        if (!NuGetVersion.TryParse(previous, out var baseline))
            return $"Invalid prior {name} version '{previous}'.";
        return VersionComparer.VersionRelease.Compare(candidate, baseline) > 0
            ? null
            : $"{name} version '{version}' must be higher than '{previous}'. Build metadata does not advance a version.";
    }
}
