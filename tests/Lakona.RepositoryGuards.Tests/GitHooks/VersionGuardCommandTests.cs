using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed class VersionGuardCommandTests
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
        repository.Stage(Hub, Package("Lakona.Hub", "1.0.2"));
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

        var runtime = "artifacts/version-guard/bin/Lakona.VersionGuard/release/Lakona.VersionGuard.runtimeconfig.json";
        var original = File.ReadAllText(Path.Combine(repository.Root, runtime));
        repository.WriteFile(runtime, "{}");
        Assert.Equal(2, Run(repository, Graph).ExitCode);
        File.WriteAllText(Path.Combine(repository.Root, runtime), original);
        repository.WriteFile(Project + "NewRule.cs", "// new rule");
        Assert.Contains("stale", Run(repository, Graph).StandardError);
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
            repository.WriteFile(Hub, Package("Lakona.Hub", "1.0.0"));
            repository.Commit("Initial", TestContext.Current.CancellationToken);
            repository.WriteFile(Tool, Package("Lakona.Tool", "1.0.1"));
            repository.WriteFile(Hub, Package("Lakona.Hub", "1.0.1"));
            repository.Commit("Version anchors", TestContext.Current.CancellationToken);
            return repository;
        }
        catch
        {
            repository.Dispose();
            throw;
        }
    }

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
