using Lakona.VersionGuard.HubVersions;
using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard.ProjectSystemConsumers;

namespace Lakona.VersionGuard;

internal sealed record CheckResult(string Name, string Base, string Head, IReadOnlyList<string> Failures)
{
    public bool Succeeded => Failures.Count == 0;

    public override string ToString() =>
        $"{Name} version guard ({Base} -> {Head})" + Environment.NewLine + string.Join(Environment.NewLine, Failures);
}

internal static class ReleaseVersionGuard
{
    public static CheckResult Packages(GitChangeSetReader comparison)
    {
        var candidate = PackageProjectReader.Read(comparison.Candidate);
        var baseline = PackageProjectReader.Read(comparison.VersionBaseline);
        var previous = baseline.ToDictionary(p => p.PackageId, StringComparer.OrdinalIgnoreCase);
        var toolVersion = ToolVersion(candidate);
        var failures = new List<string>();
        var bases = new List<string>();
        foreach (var group in candidate.GroupBy(project => comparison.Read(project.ProjectPath)))
        {
            var changes = group.Key;
            bases.Add(changes.BaseCommit);
            var members = group.Select(project => project.PackageId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Evaluate the full graph so changes to an older dependency still reach
            // its consumers. Each target's verdict belongs only to its own range.
            var packages = PackageVersionGuard.Evaluate(baseline, candidate, changes.ChangedPaths);
            failures.AddRange(packages.Failures.Where(f => members.Contains(f.PackageId))
                .Select(f => $"{f.PackageId} {f.CurrentVersion}: {f.Reason} (base {changes.BaseCommit})"));
            if (comparison.RequireUpgrade)
            {
                foreach (var package in group)
                {
                    var prior = comparison.PreviousVersion(package.ProjectPath,
                        previous.GetValueOrDefault(package.PackageId)?.Version, package.Version);
                    if (ReleaseUpgradePolicy.Check(package.PackageId, prior, package.Version) is { } error)
                        failures.Add(error);
                }
            }

            if (!members.Contains("Lakona.Tool")) continue;
            var tool = ProjectSystemConsumerVersionGuard.Evaluate(
                "Lakona.Tool", comparison.Candidate.Root, ToolVersion(baseline), toolVersion,
                changes.ChangedPaths, ProjectSystemReleaseInputs.Read(comparison.Candidate));
            if (!tool.Succeeded)
                failures.Add($"Bump Lakona.Tool {tool.HeadVersion} because ProjectSystem inputs changed: {string.Join(", ", tool.ChangedInputs)}");
        }

        var label = bases.Count == 1 ? bases[0] : $"{bases.Count} package version boundaries";
        return new CheckResult("packages", label, comparison.Candidate.Name, failures);
    }

    public static CheckResult Hub(GitChangeSetReader comparison)
    {
        var inputs = ProjectSystemReleaseInputs.Read(comparison.Candidate);
        var changes = comparison.Read(HubVersionProjectReader.ProjectPath);
        var baseline = HubVersionProjectReader.Read(comparison.VersionBaseline);
        var candidate = HubVersionProjectReader.Read(changes.Candidate);
        var hub = HubVersionGuard.Evaluate(comparison.Candidate.Root, baseline, candidate, changes.ChangedPaths);
        var consumer = ProjectSystemConsumerVersionGuard.Evaluate(
            "Lakona Hub", comparison.Candidate.Root, baseline, candidate, changes.ChangedPaths, inputs);

        var failures = new List<string>();
        var prior = comparison.PreviousVersion(HubVersionProjectReader.ProjectPath, baseline, candidate);
        if (comparison.RequireUpgrade && ReleaseUpgradePolicy.Check("Lakona.Hub", prior, candidate) is { } error)
            failures.Add(error);
        if (!hub.Succeeded || !consumer.Succeeded)
        {
            var paths = hub.ChangedInputs.Union(consumer.ChangedInputs, StringComparer.Ordinal).Order(StringComparer.Ordinal);
            failures.Add($"Bump {HubVersionProjectReader.ProjectPath} ({candidate}) because Hub inputs changed: {string.Join(", ", paths)}");
        }

        return new CheckResult("hub", changes.BaseCommit, changes.Candidate.Name, failures);
    }

    private static string ToolVersion(IReadOnlyList<PackageProject> projects) =>
        projects.Single(project => project.PackageId == "Lakona.Tool").Version;
}
