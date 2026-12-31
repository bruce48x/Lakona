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
        var changes = comparison.Read();
        var baseline = PackageProjectReader.Read(changes.Baseline);
        var candidate = PackageProjectReader.Read(changes.Candidate);
        var packages = PackageVersionGuard.Evaluate(baseline, candidate, changes.ChangedPaths);
        var tool = ProjectSystemConsumerVersionGuard.Evaluate(
            "Lakona.Tool", comparison.Candidate.Root, ToolVersion(baseline), ToolVersion(candidate),
            changes.ChangedPaths, ProjectSystemReleaseInputs.Read(comparison.Candidate));

        var failures = packages.Failures.Select(f => $"{f.PackageId} {f.CurrentVersion}: {f.Reason}").ToList();
        if (comparison.RequireUpgrade)
            failures.AddRange(ReleaseUpgradePolicy.Packages(baseline, candidate));
        if (!tool.Succeeded)
            failures.Add($"Bump Lakona.Tool {tool.HeadVersion} because ProjectSystem inputs changed: {string.Join(", ", tool.ChangedInputs)}");

        return new CheckResult("packages", changes.Baseline.Name, changes.Candidate.Name, failures);
    }

    public static CheckResult Hub(GitChangeSetReader comparison)
    {
        var inputs = ProjectSystemReleaseInputs.Read(comparison.Candidate);
        var changes = comparison.Read(HubVersionGuard.CreateScope(inputs));
        var baseline = HubVersionProjectReader.Read(changes.Baseline);
        var candidate = HubVersionProjectReader.Read(changes.Candidate);
        var hub = HubVersionGuard.Evaluate(comparison.Candidate.Root, baseline, candidate, changes.ChangedPaths);
        var consumer = ProjectSystemConsumerVersionGuard.Evaluate(
            "Lakona Hub", comparison.Candidate.Root, baseline, candidate, changes.ChangedPaths, inputs);

        var failures = new List<string>();
        if (comparison.RequireUpgrade && ReleaseUpgradePolicy.Check("Lakona.Hub", baseline, candidate) is { } error)
            failures.Add(error);
        if (!hub.Succeeded || !consumer.Succeeded)
        {
            var paths = hub.ChangedInputs.Union(consumer.ChangedInputs, StringComparer.Ordinal).Order(StringComparer.Ordinal);
            failures.Add($"Bump {HubVersionProjectReader.ProjectPath} ({candidate}) because Hub inputs changed: {string.Join(", ", paths)}");
        }

        return new CheckResult("hub", changes.Baseline.Name, changes.Candidate.Name, failures);
    }

    private static string ToolVersion(IReadOnlyList<PackageProject> projects) =>
        projects.Single(project => project.PackageId == "Lakona.Tool").Version;
}
