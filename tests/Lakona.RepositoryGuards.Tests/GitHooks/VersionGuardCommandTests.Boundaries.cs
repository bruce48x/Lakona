using Lakona.VersionGuard;
using Lakona.VersionGuard.PackageVersions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    private const string Independent = "src/Independent/Independent.csproj";
    private const string Input = "src/Independent/README.md";

    [Fact]
    public void Each_package_has_its_own_committed_version_boundary()
    {
        using var repository = CreateRepository();
        CheckResult Validate() =>
            ReleaseVersionGuard.Packages(new GitChangeSetReader(repository.Reader, GuardRange.Development));
        var token = TestContext.Current.CancellationToken;
        repository.WriteFile(Independent, Package("Independent", "1.0.0"));
        repository.WriteFile(Input, "initial");
        repository.Commit("Introduce the package", token);
        repository.WriteFile(Independent, Package("Independent", "1.0.1"));
        repository.WriteFile(Input, "first release");
        var release = repository.Commit("Release without changing Tool", token);
        Assert.True(Validate().Succeeded);

        repository.WriteFile(Input, "next release");
        Assert.Contains("Independent", Assert.Single(Validate().Failures));
        repository.Commit("Edit an already released package", token);
        repository.WriteFile(Input, "first release");
        Assert.True(Validate().Succeeded);
        repository.WriteFile(Input, "next release");
        repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.2"));
        repository.Commit("Release something unrelated", token);
        Assert.Contains("Independent", Assert.Single(Validate().Failures));
        repository.WriteFile(Independent, Package("Independent", "1.0.2"));
        Assert.True(Validate().Succeeded);
        var repaired = repository.Commit("Complete the next release", token);
        Assert.True(Validate().Succeeded);
        Assert.True(Validate().Succeeded);
        Assert.True(ReleaseVersionGuard.Packages(new GitChangeSetReader(
            repository.Reader, GuardRange.Commits(release, repaired))).Succeeded);
    }

    [Fact]
    public void An_unchanged_project_version_does_not_reset_its_own_or_its_consumers_history()
    {
        using var repository = CreateRepository();
        var token = TestContext.Current.CancellationToken;
        repository.WriteFile(Independent, Package("Independent", "1.0.0"));
        const string consumer = "src/Consumer/Consumer.csproj";
        repository.WriteFile(consumer, Package("Consumer", "1.0.0").Replace("</Project>",
            """<ItemGroup><ProjectReference Include="../Independent/Independent.csproj" /></ItemGroup></Project>"""));
        repository.Commit("Introduce packages", token);
        repository.WriteFile(Independent, Package("Independent", "1.0.0") + "\n<!-- Packaging -->");
        repository.Commit("Keep the declared version", token);
        var failures = ReleaseVersionGuard.Packages(
            new GitChangeSetReader(repository.Reader, GuardRange.Development)).Failures;
        Assert.Equal(2, failures.Count);
        Assert.Contains(failures, reason => reason.Contains("Consumer -> Independent"));
        Assert.Contains(failures, reason => reason.StartsWith("Independent ", StringComparison.Ordinal));

        repository.WriteFile(Independent, Package("Independent", "1.0.1"));
        repository.Commit("Only bump the dependency", token);
        Assert.Contains("Consumer -> Independent", Assert.Single(ReleaseVersionGuard.Packages(
            new GitChangeSetReader(repository.Reader, GuardRange.Development)).Failures));
    }

    [Fact]
    public void A_merge_uses_the_version_seen_on_the_target_branch()
    {
        using var repository = CreateRepository();
        var token = TestContext.Current.CancellationToken;
        var initial = repository.Head;
        repository.Stage(Tool, Package("Lakona.Tool", "1.0.2"));
        var feature = repository.CommitTree(initial);
        repository.Stage("src/Lakona.Tool/Feature.cs", "merged input");
        var merge = repository.CommitTree(initial, feature);
        var git = repository.CreateProcess("git");
        foreach (var argument in new[] { "update-ref", "HEAD", merge, initial })
            git.ArgumentList.Add(argument);
        var moved = FixtureProcess.Run(git, token);
        Assert.True(moved.ExitCode == 0, moved.StandardError);

        var comparison = new GitChangeSetReader(repository.Reader, GuardRange.Development);
        Assert.Equal(merge, comparison.Read(Tool).BaseCommit);
        Assert.True(ReleaseVersionGuard.Packages(comparison).Succeeded);
        repository.WriteFile("src/Lakona.Tool/Feature.cs", "after merge");
        var changed = new GitChangeSetReader(repository.Reader, GuardRange.Development);
        Assert.Contains("Lakona.Tool", Assert.Single(ReleaseVersionGuard.Packages(changed).Failures));
    }

    [Fact]
    public void Development_still_checks_the_direction_of_the_latest_committed_version_change()
    {
        using var repository = CreateRepository();
        repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.0"));
        repository.WriteFile(Hub, HubProject("1.0.0"));
        repository.Commit("Lower both versions", TestContext.Current.CancellationToken);
        var changes = new GitChangeSetReader(repository.Reader, GuardRange.Development);
        Assert.Contains("higher", Assert.Single(ReleaseVersionGuard.Packages(changes).Failures));
        Assert.Contains("higher", Assert.Single(ReleaseVersionGuard.Hub(changes).Failures));
    }

    [Theory]
    [InlineData("add")]
    [InlineData("modify")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("internal")]
    public void Public_skills_share_the_same_release_boundaries_in_both_consumers(string operation)
    {
        using var repository = CreateRepository();
        var token = TestContext.Current.CancellationToken;
        const string skill = "skills/shared/SKILL.md";
        if (operation is not "add" and not "internal")
            repository.WriteFile(skill, "initial");
        repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.2"));
        repository.WriteFile(Hub, HubProject("1.0.2"));
        var baseline = repository.Commit("Bump both consumers", token);
        switch (operation)
        {
            case "rename":
            case "delete":
                if (operation == "rename")
                    repository.WriteFile("skills/moved/SKILL.md", "initial");
                repository.Remove(skill);
                break;
            case "internal":
                repository.WriteFile(".agents/skills/shared/SKILL.md", "internal");
                break;
            default:
                repository.WriteFile(skill, "edited");
                break;
        }

        void Check(GuardRange range)
        {
            var comparison = new GitChangeSetReader(repository.Reader, range);
            var packages = ReleaseVersionGuard.Packages(comparison);
            var hub = ReleaseVersionGuard.Hub(comparison);
            Assert.Equal(operation == "internal", packages.Succeeded);
            Assert.Equal(operation == "internal", hub.Succeeded);
            if (operation == "internal") return;
            Assert.Contains(skill, Assert.Single(packages.Failures));
            Assert.Contains(skill, Assert.Single(hub.Failures));
        }

        Check(GuardRange.Development);
        var candidate = repository.Commit("Change a skill", token);
        Check(GuardRange.Development);
        Check(GuardRange.Commits(baseline, candidate));
        Assert.Equal(operation == "internal" ? "none" : "all",
            ReleaseScope.Resolve(repository.Reader, baseline, candidate));
    }
}
