using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    private const string Check = "scripts/check-release-version-guards.ps1";
    private const string Graph = "scripts/nuget/check-package-version-graph.ps1";
    private const string Host = "scripts/git/version-guard.ps1";
    private const string Project = "scripts/Lakona.VersionGuard/";
    private const string Tool = "src/Lakona.Tool/Lakona.Tool.csproj";
    private const string Hub = "src/Lakona.Hub/Lakona.Hub.csproj";

    [Fact]
    public void Hook_and_manual_check_require_current_executable_and_complete_results()
    {
        using var repository = CreateRepository();
        var baseline = repository.Head;
        repository.Stage("src/Lakona.Tool/Feature.cs", "changed");
        repository.Stage("src/Lakona.Hub/界面.cs", "changed");

        // Neither an unrestored test project nor a different build output is a prepared guard.
        repository.WriteFile("artifacts/test/bin/Lakona.VersionGuard/debug/Lakona.VersionGuard.dll", "unrelated");
        foreach (var script in new[] { Check, Graph })
        {
            var cold = Run(repository, script);
            Assert.Equal(2, cold.ExitCode);
            Assert.Contains("-Prepare", cold.StandardError);
        }

        var install = Run(repository, "scripts/git/install-hooks.ps1");
        Assert.True(install.ExitCode == 0, install.StandardError + install.StandardOutput);
        var missing = Run(repository, Check);
        Assert.True(missing.ExitCode == 1, missing.StandardError + missing.StandardOutput);
        Assert.Contains("Lakona.Tool", missing.StandardError);
        Assert.Contains("Lakona.Hub", missing.StandardError);
        Assert.Equal(1, Run(repository, Graph).ExitCode);
        var rejected = Assert.Throws<InvalidOperationException>(() =>
            repository.Commit("Without bump", TestContext.Current.CancellationToken));
        Assert.Contains("Lakona.Tool", rejected.Message);
        Assert.Equal(baseline, repository.Head);

        repository.Stage(Tool, Package("Lakona.Tool", "1.0.2"));
        repository.Stage(Hub, HubProject("1.0.2"));
        var accepted = repository.Commit("With bump", TestContext.Current.CancellationToken);
        var range = Run(repository, Graph, "-Base", baseline, "-Head", accepted);
        Assert.True(range.ExitCode == 0, range.StandardError + range.StandardOutput);
        Assert.Contains("packages version guard", range.StandardOutput);
        Assert.Equal(3, Run(repository, Graph, "-Base", "unknown-ref").ExitCode);

        var silent = repository.CreateProcess("pwsh");
        silent.ArgumentList.Add("-NoProfile");
        silent.ArgumentList.Add("-Command");
        silent.ArgumentList.Add("function dotnet { $global:LASTEXITCODE = 0 }; & ./" + Graph + "; exit $LASTEXITCODE");
        var skipped = FixtureProcess.Run(silent, TestContext.Current.CancellationToken);
        Assert.Equal(2, skipped.ExitCode);
        Assert.Contains("no result", skipped.StandardError);

        var runtime = $"{CurrentDirectory(repository)}/Lakona.VersionGuard.runtimeconfig.json";
        var original = File.ReadAllText(Path.Combine(repository.Root, runtime));
        repository.WriteFile(runtime, "{}");
        Assert.Equal(2, Run(repository, Graph).ExitCode);
        File.WriteAllText(Path.Combine(repository.Root, runtime), original);
        repository.WriteFile(Project + "NewRule.cs", "// new rule");
        Assert.Contains("stale", Run(repository, Graph).StandardError);
    }

    [Fact]
    public void Staged_and_explicit_checks_are_independent_of_worktree_and_default_index()
    {
        using var repository = CreateRepository();
        var prepared = Run(repository, Host, "-Prepare");
        Assert.True(prepared.ExitCode == 0, prepared.StandardError + prepared.StandardOutput);
        repository.Stage("src/Lakona.Hub/界面.cs", "staged");
        repository.WriteFile(Hub, HubProject("1.0.2"));
        var missing = Run(repository, Check);
        Assert.True(missing.ExitCode == 1, missing.StandardError + missing.StandardOutput);
        Assert.Contains("界面.cs", missing.StandardError);

        const string placeholder = "src/Lakona.Tool/Intent.cs";
        repository.WriteFile(placeholder, "pending");
        repository.RegisterIntentToAdd(placeholder);
        var alternate = Path.Combine(repository.Root, ".git", "partial");
        File.Copy(Path.Combine(repository.Root, ".git", "index"), alternate);
        var before = File.ReadAllBytes(alternate);
        repository.Stage(Hub, HubProject("1.0.2"));
        repository.WriteFile(Hub, HubProject("1.0.1"));
        repository.WriteFile("src/Lakona.ProjectSystem/Lakona.ProjectSystem.csproj", "not XML");
        repository.WriteFile("src/Lakona.Tool/Untracked.cs", "not staged");
        var accepted = Run(repository, Check);
        Assert.True(accepted.ExitCode == 0, accepted.StandardError + accepted.StandardOutput);
        Assert.Contains("INDEX", accepted.StandardOutput);
        var partial = repository.CreateProcess("pwsh");
        partial.Environment["GIT_INDEX_FILE"] = alternate;
        partial.Environment["LAKONA_HUB_VERSION_GUARD_HEAD"] = "HEAD";
        partial.Environment["LAKONA_HUB_VERSION_GUARD_BASE"] = "HEAD^";
        foreach (var arg in new[] { "-NoProfile", "-File", Check })
            partial.ArgumentList.Add(arg);
        var rejected = FixtureProcess.Run(partial, TestContext.Current.CancellationToken);
        Assert.Equal(1, rejected.ExitCode);
        Assert.Contains("界面.cs", rejected.StandardError);
        Assert.DoesNotContain(placeholder, rejected.StandardError);
        Assert.Equal(before, File.ReadAllBytes(alternate));

        var explicitRange = Run(repository, Graph, "-Base", "HEAD^", "-Head", "HEAD");
        Assert.True(explicitRange.ExitCode == 0, explicitRange.StandardError + explicitRange.StandardOutput);
        Assert.Equal(3, Run(repository, Graph).ExitCode);
    }

    [Fact]
    public void Captured_index_includes_move_sources_and_cannot_follow_later_staging()
    {
        using var repository = CreateRepository();
        repository.Remove("src/Lakona.Hub/旧名.cs");
        repository.Stage("docs/moved.cs", "unchanged");
        var first = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        Assert.Equal(2, Run(repository, Check).ExitCode);
        repository.Stage(Hub, HubProject("1.0.2"));
        var second = new GitChangeSetReader(repository.Reader, GuardRange.Staged);
        var failure = Assert.Single(ReleaseVersionGuard.Hub(first).Failures);
        Assert.Contains("旧名.cs", failure);
        Assert.True(ReleaseVersionGuard.Hub(second).Succeeded);
    }

    [Fact]
    public void Unreadable_index_cannot_be_reported_as_an_irrelevant_change()
    {
        using var repository = CreateRepository();
        repository.WriteFile(".git/index", "invalid index");
        var result = Run(repository, Check);
        Assert.Equal(3, result.ExitCode);
        Assert.DoesNotContain("Skipping", result.StandardOutput);
    }

    private static TemporaryGitRepository CreateRepository()
    {
        var repository = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
        try
        {
            var source = RepositoryRoot.Find();
            foreach (var path in new[] { Check, Graph, Host, "scripts/git/install-hooks.ps1", "scripts/git/pre-commit.ps1",
                         ".githooks/pre-commit", ".githooks/pre-push", "tests/Lakona.RepositoryGuards.Tests/Lakona.RepositoryGuards.Tests.csproj" })
                repository.WriteFile(path, File.ReadAllText(Path.Combine(source, path)));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(repository.Root, ".githooks/pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            var project = Path.Combine(source, Project);
            foreach (var path in Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(project, path).Replace('\\', '/');
                if (relative.StartsWith("bin/") || relative.StartsWith("obj/"))
                    continue;
                repository.WriteFile(Project + relative, File.ReadAllText(path));
            }
            repository.WriteFile(".gitignore", "artifacts/\nbin/\nobj/\n");
            repository.WriteFile("src/Lakona.ProjectSystem/Lakona.ProjectSystem.csproj", "<Project/>");
            repository.WriteFile("src/Lakona.Hub/旧名.cs", "unchanged");
            repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.0"));
            repository.WriteFile(Hub, HubProject("1.0.0"));
            repository.Commit("Initial", TestContext.Current.CancellationToken);
            repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.1"));
            repository.WriteFile(Hub, HubProject("1.0.1"));
            repository.Commit("Version anchors", TestContext.Current.CancellationToken);
            return repository;
        }
        catch
        {
            repository.Dispose();
            throw;
        }
    }

    private static string HubProject(string version) =>
        $"<Project><PropertyGroup><IsPackable>false</IsPackable><Version>{version}</Version></PropertyGroup></Project>";

    private static string Package(string name, string version) =>
        $"<Project><PropertyGroup><PackageId>{name}</PackageId><Version>{version}</Version></PropertyGroup></Project>";

    private static FixtureProcess Run(TemporaryGitRepository repository, string script, params string[] arguments)
    {
        var info = repository.CreateProcess("pwsh");
        foreach (var argument in new[] { "-NoProfile", "-File", script }.Concat(arguments))
            info.ArgumentList.Add(argument);
        info.Environment.Remove("LAKONA_VERSION_GUARD_BASE");
        info.Environment.Remove("LAKONA_VERSION_GUARD_HEAD");
        return FixtureProcess.Run(info, TestContext.Current.CancellationToken);
    }
}
