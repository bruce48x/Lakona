using Lakona.VersionGuard;
using Lakona.VersionGuard.PackageVersions;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    [Theory]
    [InlineData("2.0.0", "1.99.99", false)]
    [InlineData("2.0.0", "2.0.0.0", false)]
    [InlineData("2.0.0", "2.0.0+repack", false)]
    [InlineData("2.0.0-alpha", "2.0.0-ALPHA", false)]
    [InlineData("2.0.0-preview.2", "2.0.0-preview.10", true)]
    [InlineData("2.0.0-preview.10", "2.0.0-preview.2", false)]
    [InlineData("2.0.0", "2.0.0-preview.10", false)]
    [InlineData("2.0.0-preview.10", "2.0.0", true)]
    [InlineData("2.0.0", "2.0.1", true)]
    [InlineData("2.0.0", "2.0.0", true)]
    [InlineData(null, "invalid", false)]
    [InlineData(null, "0.1.0", true)]
    public void Version_precedence_excludes_relabels_and_metadata(string? previous, string candidate, bool allowed)
    {
        Assert.Equal(allowed, ReleaseUpgradePolicy.Check("Fixture", previous, candidate) == null);
    }

    [Fact]
    public void Hub_release_requires_a_stable_version_above_all_existing_stable_tags()
    {
        using var repository = CreateRepository();
        repository.AnnotateHead("hub-v1.0.8");
        repository.AnnotateHead("hub-v1.0.10");
        repository.AnnotateHead("hub-v1.1.0-preview.1");
        var script = Path.Combine(RepositoryRoot.Find(), "scripts/hub/Get-HubReleaseVersion.ps1");
        foreach (var invalid in new[] { "1.0.9", "1.0.10", "1.0.11-preview.1", "1.0.11.0" })
        {
            repository.WriteFile(Hub, HubProject(invalid));
            var rejected = Run(repository, script, "-RepositoryRoot", repository.Root);
            Assert.NotEqual(0, rejected.ExitCode);
            Assert.Contains(invalid, rejected.StandardError);
        }
        repository.WriteFile(Hub, HubProject("1.0.11"));
        var valid = Run(repository, script, "-RepositoryRoot", repository.Root);
        Assert.True(valid.ExitCode == 0, valid.StandardError);
        Assert.Equal("1.0.11", valid.StandardOutput.Trim());
    }

    [Fact]
    public void Downgrades_are_rejected_for_staging_and_publishing_but_diagnostics_can_compare_backwards()
    {
        using var repository = CreateRepository();
        var prior = repository.Head;
        repository.Stage(Tool, Package("Lakona.Tool", "0.9.9"));
        repository.Stage(Hub, HubProject("0.9.9"));
        var staged = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.Contains("higher", Assert.Single(ReleaseVersionGuard.Packages(staged).Failures));
        Assert.Contains("higher", Assert.Single(ReleaseVersionGuard.Hub(staged).Failures));
        var rolledBack = repository.Commit("Lower versions", TestContext.Current.CancellationToken);
        var historical = new GitChangeSetReader(repository.Reader, GuardRange.Commits(prior, rolledBack));
        Assert.True(ReleaseVersionGuard.Packages(historical).Succeeded);
        Assert.True(ReleaseVersionGuard.Hub(historical).Succeeded);
        var error = Assert.Throws<InvalidDataException>(() => ReleaseScope.Resolve(repository.Reader, prior, rolledBack));
        Assert.Contains("Lakona.Hub", error.Message);
        Assert.Contains("Lakona.Tool", error.Message);
    }
}
