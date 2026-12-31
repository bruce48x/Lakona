using Lakona.VersionGuard;
using Lakona.VersionGuard.PackageVersions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    [Fact]
    public void Intent_to_add_preserves_the_commit_tree_but_staging_an_empty_file_changes_it()
    {
        using var repository = CreateRepository();
        const string placeholder = "src/Lakona.Hub/Pending.cs";
        repository.WriteFile(placeholder, "pending");
        repository.RegisterIntentToAdd(placeholder);
        var skipped = Run(repository, Check);
        Assert.Equal(0, skipped.ExitCode);
        Assert.Contains("Skipping", skipped.StandardOutput);

        // Keep the prefilter open while comparing two representations of the same tree.
        repository.Stage("src/notes.md", "notes");
        var tree = repository.WriteTree();
        var original = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.True(ReleaseVersionGuard.Hub(original).Succeeded);
        const string path = "src/Lakona.Hub/Empty.cs";
        repository.WriteFile(path, "");
        repository.RegisterIntentToAdd(path);
        Assert.Equal(tree, repository.WriteTree());
        var withIntent = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.True(ReleaseVersionGuard.Hub(withIntent).Succeeded);
        Assert.True(ReleaseVersionGuard.Packages(withIntent).Succeeded);

        repository.Stage(path, "");
        Assert.NotEqual(tree, repository.WriteTree());
        var staged = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        var failure = Assert.Single(ReleaseVersionGuard.Hub(staged).Failures);
        Assert.Contains(path, failure);
        Assert.DoesNotContain(placeholder, failure);
    }

    [Theory]
    [InlineData("src/Lakona.Tool/新功能.cs")]
    [InlineData("skills/lakona-implement-service/SKILL.md")]
    [InlineData("scripts/hub/New-Package.ps1")]
    [InlineData(".github/workflows/publish-hub.yml")]
    [InlineData(".github/workflows/publish-nuget.yml")]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    [InlineData("global.json")]
    [InlineData("build/Common.props")]
    [InlineData("Build/Nested/Common.TARGETS")]
    public void Prefilter_never_skips_an_input_that_requires_a_version_bump(string path)
    {
        using var repository = CreateRepository();
        repository.Stage(path, "release input");
        var comparison = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.False(ReleaseVersionGuard.Packages(comparison).Succeeded && ReleaseVersionGuard.Hub(comparison).Succeeded);

        // A cold guard must reach the preparation check. No build is needed for each path.
        var result = Run(repository, Check);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("has not been prepared", result.StandardError);
        Assert.Contains("Checking release version guards before commit", result.StandardOutput);
    }

    [Fact]
    public void Unmerged_index_cannot_be_used_as_a_commit_snapshot()
    {
        using var repository = CreateRepository();
        repository.WriteFile(Hub, Package("Lakona.Hub", "1.0.3"));
        repository.Commit("Alternative Hub version", TestContext.Current.CancellationToken);
        var merge = repository.CreateProcess("git");
        foreach (var arg in new[] { "read-tree", "-m", "HEAD~2", "HEAD", "HEAD~1" })
            merge.ArgumentList.Add(arg);
        var result = FixtureProcess.Run(merge, TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.StandardError);
        var error = Assert.Throws<InvalidDataException>(() => new GitChangeSetReader(repository.Reader, GuardRange.Staged));
        Assert.Contains(Hub, error.Message);
    }

    [Fact]
    public void ProjectSystem_consumers_follow_the_selected_index_even_with_valid_worktree_xml()
    {
        using var repository = CreateRepository();
        const string project = "src/Lakona.ProjectSystem/Lakona.ProjectSystem.csproj";
        const string input = "src/Shared/Shared.csproj";
        repository.WriteFile(project, """
            <Project><XmlPeek XmlInputPath="../Shared/Shared.csproj" Query="/Project/PropertyGroup/Version/text()" /></Project>
            """);
        repository.WriteFile(input, "<Project/>");
        repository.Commit("Consume Shared version", TestContext.Current.CancellationToken);
        repository.Stage(input, "<Project><PropertyGroup><Version>2</Version></PropertyGroup></Project>");
        repository.WriteFile(project, "<Project/>");
        var comparison = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.Contains(input, Assert.Single(ReleaseVersionGuard.Packages(comparison).Failures));
        Assert.Contains(input, Assert.Single(ReleaseVersionGuard.Hub(comparison).Failures));
    }
}
