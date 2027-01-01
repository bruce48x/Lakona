using Lakona.VersionGuard;
using Lakona.VersionGuard.ProjectSystemConsumers;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Lakona.RepositoryGuards.Tests;

public sealed class WorkflowTriggerTests
{
    [Flags]
    private enum Checks { None = 0, Repository = 1, Samples = 2, Docs = 4 }

    private const Checks Shared = Checks.Repository | Checks.Samples;
    private const Checks Documentation = Checks.Repository | Checks.Docs;
    private static readonly (string Path, Checks Checks, string Release)[] Cases =
    [
        (".githooks/pre-push", Checks.Repository, "none"),
        ("scripts/check-release-version-guards.ps1", Checks.Repository, "none"),
        ("scripts/git/version-guard.ps1", Checks.Repository, "none"),
        ("scripts/Lakona.VersionGuard/PackageVersions/PackageVersionGuard.cs", Checks.Repository, "none"),
        ("scripts/nuget/check-package-version-graph.ps1", Checks.Repository, "none"),
        ("scripts/nuget/ReleaseChannel.ps1", Checks.Repository, "none"),
        ("scripts/testing/TestEvidence.ps1", Shared, "none"),
        ("scripts/game/ci/server_package.py", Checks.Repository, "none"),
        ("scripts/game/ci/verify-lakona-tool-web.ps1", Checks.Repository, "none"),
        ("tests/Web/lifecycle.mjs", Checks.Repository, "none"),
        ("tests/Web/arena.mjs", Checks.Repository, "none"),
        ("global.json", Shared, "all"),
        ("Directory.Build.targets", Shared, "all"),
        ("Directory.Build.props", Shared, "all"),
        ("build/Shared.props", Shared, "all"),
        ("build/子目录/shared file.TARGETS", Shared, "all"),
        ("build/README.md", Shared, "none"),
        ("scripts/rpc/check-docs-consistency.ps1", Documentation, "none"),
        ("scripts/rpc/docs-consistency-rules.ps1", Documentation, "none"),
        ("docs/contributing/testing.md", Checks.Docs, "none"),
        ("scripts/unity/restore-samples.ps1", Checks.Samples, "none"),
        ("tests/Lakona.RepositoryGuards.Tests/UnityPackages.cs", Shared, "none"),
        ("src/Lakona.Rpc.Transport.Tcp/Listener.cs", Shared, "nuget"),
        ("src/Lakona.ProjectSystem/Generation/Writer.cs", Shared, "all"),
        ("skills/public/SKILL.md", Checks.Repository, "all"),
        (".github/workflows/publish-nuget.yml", Checks.Repository, "all"),
        (".github/workflows/pages.yml", Checks.Docs, "none"),
        (".github/workflows/sourcegen-sample-check.yml", Checks.Samples, "none"),
        ("notes/Directory.Build.props", Checks.None, "none")
    ];

    [Fact]
    public void Push_and_pull_request_filters_select_the_intended_checks_independently_of_publication()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = TemporaryGitRepository.Create(token);
        foreach (var item in Cases)
            fixture.WriteFile(item.Path, "changed");
        fixture.Commit("Workflow path examples", token);

        var inputs = ProjectSystemReleaseInputs.Create();
        foreach (var item in Cases)
            Assert.Equal(item.Release, ReleaseScope.Select([item.Path], inputs));

        Verify(fixture, "publish-nuget.yml", Checks.Repository, token);
        Verify(fixture, "sourcegen-sample-check.yml", Checks.Samples, token);
        Verify(fixture, "pages.yml", Checks.Docs, token);
    }

    private static void Verify(TemporaryGitRepository fixture, string file, Checks check, CancellationToken token)
    {
        using var reader = File.OpenText(Path.Combine(RepositoryRoot.Find(), ".github", "workflows", file));
        var yaml = new YamlStream();
        yaml.Load(reader);
        var events = Assert.Single(yaml.Documents).RootNode["on"];
        Assert.Contains("main", ((YamlSequenceNode)events["push"]["branches"]).Select(n => n.ToString()));
        var push = ((YamlSequenceNode)events["push"]["paths"]).Select(n => n.ToString()).ToArray();
        var pr = ((YamlSequenceNode)events["pull_request"]["paths"]).Select(n => n.ToString()).ToArray();
        Assert.Equal(push, pr);

        // The workflows use positive path globs shared by Git and Actions.
        // Git evaluates them against literal fixture paths, including spaces and Unicode.
        var info = fixture.CreateProcess("git");
        foreach (var arg in new[] { "ls-files", "-z", "--" })
            info.ArgumentList.Add(arg);
        foreach (var pattern in push)
        {
            Assert.DoesNotMatch(@"[!?+]", pattern);
            info.ArgumentList.Add(":(glob)" + pattern);
        }

        var result = FixtureProcess.Run(info, token);
        Assert.True(result.ExitCode == 0, result.StandardError);
        var actual = result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Cases.Where(item => item.Checks.HasFlag(check)).Select(item => item.Path).Order(StringComparer.Ordinal),
            actual.Order(StringComparer.Ordinal));
    }
}
