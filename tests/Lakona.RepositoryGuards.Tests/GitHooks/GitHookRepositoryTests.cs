using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed class GitHookRepositoryTests
{
    [Fact]
    public void Install_script_configures_tracked_hooks_path()
    {
        using var fixture = GitHookFixture.Create();

        var result = fixture.RunPowerShell(
            fixture.RepositoryInstallScript,
            "-RepositoryRoot",
            fixture.Root);

        AssertPowerShellSucceeded(result);
        Assert.Equal(".githooks", fixture.Repository.HooksPath);
        var prePushHook = File.ReadAllText(Path.Combine(fixture.Root, ".githooks", "pre-push"));
        Assert.Contains("scripts/git/pre-push.ps1", prePushHook, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Install_script_retries_a_transient_git_config_lock()
    {
        using var fixture = GitHookFixture.Create();
        var configLockPath = Path.Combine(fixture.Root, ".git", "config.lock");
        await File.WriteAllTextAsync(configLockPath, "occupied", TestContext.Current.CancellationToken);
        var releaseLock = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            File.Delete(configLockPath);
        }, TestContext.Current.CancellationToken);

        var result = fixture.RunPowerShell(
            fixture.RepositoryInstallScript,
            "-RepositoryRoot",
            fixture.Root);
        await releaseLock;

        AssertPowerShellSucceeded(result);
        Assert.Equal(".githooks", fixture.Repository.HooksPath);
    }

    [Fact]
    public void Pre_commit_always_invokes_guard()
    {
        using var fixture = GitHookFixture.Create();
        fixture.Stage("docs/note.md", "documentation");

        var result = fixture.RunPowerShell(
            fixture.RepositoryPreCommitScript,
            "-RepositoryRoot",
            fixture.Root);

        Assert.Equal(GitHookFixture.GuardFailureExitCode, result.ExitCode);
        Assert.Contains("Release guard invoked", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_guard_skips_non_release_changes()
    {
        using var fixture = GitHookFixture.Create(useRealGuard: true);
        fixture.Stage(".github/workflows/pages.yml", "documentation workflow");

        var result = fixture.RunPowerShell(
            fixture.RepositoryGuardScript,
            "-RepositoryRoot",
            fixture.Root);

        AssertPowerShellSucceeded(result);
        Assert.Contains("Skipping release version guards", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void Repository_test_script_runs_projects_sequentially_with_isolated_artifacts()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var testScript = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "test.ps1"));
        var normalized = testScript.Replace('\\', '/');

        Assert.Contains("Get-ChildItem", normalized, StringComparison.Ordinal);
        Assert.Contains("Sort-Object FullName", normalized, StringComparison.Ordinal);
        Assert.Contains("foreach ($project in $projects)", normalized, StringComparison.Ordinal);
        Assert.Contains("dotnet build $solution --artifacts-path", normalized, StringComparison.Ordinal);
        Assert.Contains("testing/Invoke-TestSuite.ps1", normalized, StringComparison.Ordinal);
        Assert.Contains("-Project $project.FullName -Suite $suite -NoBuild", normalized, StringComparison.Ordinal);
        Assert.Contains("-Suite CacheAllocation", normalized, StringComparison.Ordinal);
        Assert.Contains("if ($LASTEXITCODE -ne 0)", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet test $solution", normalized, StringComparison.Ordinal);
        Assert.Contains("--artifacts-path", normalized, StringComparison.Ordinal);
        Assert.Contains("artifacts/test", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("--no-restore", normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void Repository_test_solution_contains_every_test_project()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var testsRoot = Path.Combine(repositoryRoot, "tests");
        var expected = Directory
            .GetFiles(testsRoot, "*.csproj", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(testsRoot, path).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var actual = System.Xml.Linq.XDocument
            .Load(Path.Combine(testsRoot, "Tests.slnx"))
            .Descendants("Project")
            .Select(element => (string?)element.Attribute("Path"))
            .Where(static path => path is not null)
            .Select(static path => path!)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Pre_push_runs_repository_tests_before_local_feed_e2e_and_propagates_e2e_failure()
    {
        using var fixture = GitHookFixture.Create();

        var result = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);

        Assert.Equal(GitHookFixture.E2EFailureExitCode, result.ExitCode);
        Assert.Contains("Repository tests invoked", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Running required local package E2E before push", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("LocalFeed E2E invoked", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Automatic port selection: True", result.StandardOutput, StringComparison.Ordinal);
        Assert.True(
            result.StandardOutput.IndexOf("Repository tests invoked", StringComparison.Ordinal) <
            result.StandardOutput.IndexOf("LocalFeed E2E invoked", StringComparison.Ordinal));
    }

    [Fact]
    public void Pre_push_propagates_repository_test_failure_without_running_e2e()
    {
        using var fixture = GitHookFixture.Create(GitHookFixture.RepositoryTestsFailureExitCode);

        var result = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);

        Assert.Equal(GitHookFixture.RepositoryTestsFailureExitCode, result.ExitCode);
        Assert.Contains("Repository tests invoked", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalFeed E2E invoked", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void Pre_push_reuses_successful_validation_for_the_same_clean_head_and_toolchain()
    {
        using var fixture = GitHookFixture.Create(e2eExitCode: 0);
        fixture.CommitAll();

        var first = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);
        var second = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);

        Assert.Equal(0, first.ExitCode);
        Assert.Contains("Repository tests invoked", first.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("LocalFeed E2E invoked", first.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("Reusing repository test result", second.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Reusing local package E2E result", second.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Repository tests invoked", second.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalFeed E2E invoked", second.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void Pre_push_reuses_tests_but_retries_a_failed_e2e_for_the_same_clean_head()
    {
        using var fixture = GitHookFixture.Create();
        fixture.CommitAll();

        var first = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);
        var second = fixture.RunPowerShell(
            fixture.RepositoryPrePushScript,
            "-RepositoryRoot",
            fixture.Root);

        Assert.Equal(GitHookFixture.E2EFailureExitCode, first.ExitCode);
        Assert.Contains("Repository tests invoked", first.StandardOutput, StringComparison.Ordinal);
        Assert.Equal(GitHookFixture.E2EFailureExitCode, second.ExitCode);
        Assert.Contains("Reusing repository test result", second.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Repository tests invoked", second.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("LocalFeed E2E invoked", second.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("Reusing local package E2E result", second.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void Blog_only_push_builds_committed_tip_and_propagates_build_result(int buildExit)
    {
        using var fixture = GitHookFixture.Create();
        fixture.Stage("scripts/rpc/check-docs-consistency.ps1", "param($RepositoryRoot)\nWrite-Host 'Checked docs'");
        fixture.CommitAll();
        var baseline = fixture.Repository.Head;
        fixture.Stage("blog/fixture.txt", $"Building committed blog\n{buildExit}");
        fixture.CommitAll();
        var tip = fixture.Repository.Head;
        fixture.Stage("blog/fixture.txt", "Wrong checkout\n99");

        var result = fixture.RunPushUpdates($"refs/heads/main {tip} refs/heads/main {baseline}");

        Assert.True((buildExit == 0) == (result.ExitCode == 0), result.StandardError + result.StandardOutput);
        Assert.Contains("Checked docs", result.StandardOutput);
        Assert.Contains("Installed lockfile", result.StandardOutput);
        Assert.Contains("Building committed blog", result.StandardOutput);
        Assert.DoesNotContain("Repository tests invoked", result.StandardOutput);
    }

    [Fact]
    public void Mixed_ref_push_checks_intermediate_changes_even_when_reverted()
    {
        using var fixture = GitHookFixture.Create();
        fixture.CommitAll();
        var baseline = fixture.Repository.Head;
        fixture.Stage("src/runtime.txt", "runtime");
        fixture.CommitAll();
        fixture.Repository.Remove("src/runtime.txt");
        fixture.Stage("blog/page.md", "first");
        fixture.CommitAll();
        var mixed = fixture.Repository.Head;
        fixture.Stage("blog/page.md", "second");
        fixture.CommitAll();
        var tip = fixture.Repository.Head;

        var result = fixture.RunPushUpdates(
            $"refs/heads/blog {tip} refs/heads/blog {mixed}",
            $"refs/heads/main {mixed} refs/heads/main {baseline}");

        Assert.Equal(GitHookFixture.E2EFailureExitCode, result.ExitCode);
        Assert.Contains("Repository tests invoked", result.StandardOutput);
        Assert.DoesNotContain("Validating blog-only push", result.StandardOutput);
    }

    [Fact]
    public void Pre_push_validates_each_distinct_commit_and_never_reuses_a_different_heads_stamps()
    {
        using var fixture = GitHookFixture.Create(e2eExitCode: 0);
        fixture.Stage("src/identity", "base");
        fixture.CommitAll();
        var baseline = fixture.Repository.Head;
        fixture.Stage("src/identity", "older");
        fixture.CommitAll();
        var older = fixture.Repository.Head;
        var tag = fixture.Repository.AnnotateHead("v1");
        Assert.NotEqual(older, tag);
        fixture.Stage("src/identity", "current");
        fixture.CommitAll();
        var current = fixture.Repository.Head;

        var head = $"refs/heads/main {current} refs/heads/main {baseline}";
        var other = $"refs/heads/other {older} refs/heads/other {baseline}";
        var prime = fixture.RunPushUpdates(head);
        AssertPowerShellSucceeded(prime);
        Assert.Contains("Tests saw current", prime.StandardOutput);

        var mixed = fixture.RunPushUpdates(head, other, $"refs/tags/v1 {tag} refs/tags/v1 {new string('0', 40)}");
        AssertPowerShellSucceeded(mixed);
        Assert.Contains("Reusing repository test result", mixed.StandardOutput);
        Assert.Equal(1, mixed.StandardOutput.Split("Tests saw older").Length - 1);
        Assert.Equal(1, mixed.StandardOutput.Split("E2E saw older").Length - 1);
        Assert.DoesNotContain("Tests saw current", mixed.StandardOutput);
        var retry = fixture.RunPushUpdates(other);
        AssertPowerShellSucceeded(retry);
        Assert.Contains("Reusing local package E2E result", retry.StandardOutput);
        Assert.DoesNotContain("Tests saw", retry.StandardOutput);
        Assert.Equal(current, fixture.Repository.Head);
    }

    [Fact]
    public void Pre_push_keeps_uncommitted_files_out_of_validation_and_preserves_them()
    {
        using var fixture = GitHookFixture.Create(e2eExitCode: 0);
        fixture.Stage("src/identity", "committed");
        fixture.CommitAll();
        var tip = fixture.Repository.Head;
        fixture.Stage("src/identity", "draft");
        File.WriteAllText(Path.Combine(fixture.Root, "untracked.txt"), "untracked");

        var result = fixture.RunPushUpdates($"refs/heads/new {tip} refs/heads/new {new string('0', 40)}");

        AssertPowerShellSucceeded(result);
        Assert.Contains("Tests saw committed", result.StandardOutput);
        Assert.Contains("E2E saw committed", result.StandardOutput);
        Assert.DoesNotContain("draft", result.StandardOutput);
        Assert.Equal("draft", File.ReadAllText(Path.Combine(fixture.Root, "src", "identity")).Trim());
        Assert.Equal("untracked", File.ReadAllText(Path.Combine(fixture.Root, "untracked.txt")));
    }

    [Theory]
    [InlineData("test.ps1", 0)]
    [InlineData("run-e2e.ps1", 1)]
    public void Pre_push_rejects_tree_drift_and_never_caches_the_affected_phase(string script, int successfulPhases)
    {
        using var fixture = GitHookFixture.Create(e2eExitCode: 0);
        fixture.Stage("scripts/" + script, """
            param([string]$RepositoryRoot, [string]$Feed, [switch]$FindAvailablePort, [int]$Port)
            Set-Content (Join-Path $PSScriptRoot '../changed.txt') 'changed during validation'
            exit 0
            """);
        fixture.CommitAll();
        var tip = fixture.Repository.Head;

        var result = fixture.RunPushUpdates($"refs/heads/main {tip} refs/heads/main {new string('0', 40)}");

        Assert.NotEqual(0, result.ExitCode);
        var cache = Path.Combine(fixture.Root, ".git", "lakona-validation");
        Assert.Equal(successfulPhases, Directory.Exists(cache) ? Directory.GetFiles(cache, "*.ok").Length : 0);
        if (successfulPhases == 0) Assert.DoesNotContain("LocalFeed E2E invoked", result.StandardOutput);
    }

    [Fact]
    public void Pre_push_refuses_an_unknown_commit_and_never_validates_HEAD_for_a_deletion()
    {
        using var fixture = GitHookFixture.Create(e2eExitCode: 0);
        fixture.CommitAll();
        var unknown = fixture.RunPushUpdates($"refs/heads/main {new string('1', 40)} refs/heads/main {fixture.Repository.Head}");
        Assert.NotEqual(0, unknown.ExitCode);
        Assert.DoesNotContain("Repository tests invoked", unknown.StandardOutput);
        var deleted = fixture.RunPushUpdates($"(delete) {new string('0', 40)} refs/heads/main {fixture.Repository.Head}");
        AssertPowerShellSucceeded(deleted);
        Assert.DoesNotContain("Repository tests invoked", deleted.StandardOutput);
    }

    private static void AssertPowerShellSucceeded(FixtureProcess result) =>
        Assert.True(
            result.ExitCode == 0,
            $"PowerShell exited with {result.ExitCode}.{Environment.NewLine}" +
            $"stdout:{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}" +
            $"stderr:{Environment.NewLine}{result.StandardError}");

    private sealed class GitHookFixture : IDisposable
    {
        public const int GuardFailureExitCode = 23;
        public const int E2EFailureExitCode = 24;
        public const int RepositoryTestsFailureExitCode = 25;

        private GitHookFixture(TemporaryGitRepository repository, string repositoryRoot)
        {
            Repository = repository;
            var root = repository.Root;
            RepositoryInstallScript = Path.Combine(repositoryRoot, "scripts", "git", "install-hooks.ps1");
            RepositoryPreCommitScript = Path.Combine(repositoryRoot, "scripts", "git", "pre-commit.ps1");
            RepositoryPrePushScript = Path.Combine(root, "scripts", "git", "pre-push.ps1");
            RepositoryGuardScript = Path.Combine(root, "scripts", "check-release-version-guards.ps1");
        }

        public TemporaryGitRepository Repository { get; }
        public string Root => Repository.Root;
        private string FixtureTools => Path.Combine(Root, ".git", "fixture-tools");

        public string RepositoryInstallScript { get; }

        public string RepositoryPreCommitScript { get; }

        public string RepositoryPrePushScript { get; }

        public string RepositoryGuardScript { get; }

        public static GitHookFixture Create(
            int repositoryTestExitCode = 0,
            int e2eExitCode = E2EFailureExitCode,
            bool useRealGuard = false)
        {
            var repositoryRoot = RepositoryRoot.Find();
            var repository = TemporaryGitRepository.Create(TestContext.Current.CancellationToken);
            try
            {
                var fixture = new GitHookFixture(repository, repositoryRoot);
                fixture.Prepare(repositoryRoot, repositoryTestExitCode, e2eExitCode, useRealGuard);
                return fixture;
            }
            catch
            {
                repository.Dispose();
                throw;
            }
        }

        private void Prepare(string repositoryRoot, int repositoryTestExitCode, int e2eExitCode, bool useRealGuard)
        {
            var root = Root;
            var hookSource = Path.Combine(repositoryRoot, ".githooks", "pre-commit");
            var hookTarget = Path.Combine(root, ".githooks", "pre-commit");
            Directory.CreateDirectory(Path.GetDirectoryName(hookTarget)!);
            File.Copy(hookSource, hookTarget);

            var prePushHookSource = Path.Combine(repositoryRoot, ".githooks", "pre-push");
            var prePushHookTarget = Path.Combine(root, ".githooks", "pre-push");
            File.Copy(prePushHookSource, prePushHookTarget);

            var prePushScriptSource = Path.Combine(repositoryRoot, "scripts", "git", "pre-push.ps1");
            var prePushScriptTarget = Path.Combine(root, "scripts", "git", "pre-push.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(prePushScriptTarget)!);
            File.Copy(prePushScriptSource, prePushScriptTarget);
            var guardHost = Path.Combine(root, "scripts", "git", "version-guard.ps1");
            if (useRealGuard)
                File.Copy(Path.Combine(repositoryRoot, "scripts", "git", "version-guard.ps1"), guardHost);
            else
                File.WriteAllText(guardHost, "param($RepositoryRoot, [switch]$Prepare)\nif (!$Prepare) { exit 99 }\nexit 0");

            var repositoryTestScript = Path.Combine(root, "scripts", "test.ps1");
            File.WriteAllText(
                repositoryTestScript,
                $$"""
                param([string] $RepositoryRoot)
                Write-Host "Repository tests invoked"
                if (Test-Path (Join-Path $RepositoryRoot 'src/identity')) {
                    Write-Host "Tests saw $(Get-Content (Join-Path $RepositoryRoot 'src/identity'))"
                }
                exit {{repositoryTestExitCode}}
                """);

            var e2eScript = Path.Combine(root, "scripts", "run-e2e.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(e2eScript)!);
            File.WriteAllText(
                e2eScript,
                $$"""
                param([string] $Feed, [switch] $FindAvailablePort)
                if ($Feed -ne "LocalFeed") { exit {{E2EFailureExitCode + 1}} }
                Write-Host "LocalFeed E2E invoked"
                if (Test-Path (Join-Path $PSScriptRoot '../src/identity')) {
                    Write-Host "E2E saw $(Get-Content (Join-Path $PSScriptRoot '../src/identity'))"
                }
                Write-Host "Automatic port selection: $FindAvailablePort"
                exit {{e2eExitCode}}
                """);

            var guardScript = Path.Combine(root, "scripts", "check-release-version-guards.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(guardScript)!);
            if (useRealGuard)
            {
                File.Copy(Path.Combine(repositoryRoot, "scripts", "check-release-version-guards.ps1"), guardScript);
            }
            else
            {
                File.WriteAllText(
                    guardScript,
                    $$"""
                    param([string] $RepositoryRoot)
                    Write-Host "Release guard invoked"
                    exit {{GuardFailureExitCode}}
                    """);
            }

            Directory.CreateDirectory(FixtureTools);
            var npm = Path.Combine(FixtureTools, "npm.ps1");
            File.WriteAllText(npm, """
                #!/usr/bin/env pwsh
                if ($args[0] -eq 'ci') { Write-Host 'Installed lockfile'; exit 0 }
                if (($args -join ' ') -ne 'run build') { exit 98 }
                $message, $code = Get-Content fixture.txt
                Write-Host $message
                exit ([int]$code)
                """);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(npm, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public FixtureProcess RunPushUpdates(params string[] updates)
        {
            var refsFile = Path.Combine(Root, ".git", "push-updates");
            File.WriteAllLines(refsFile, updates);
            return RunPowerShellWithPath(FixtureTools, RepositoryPrePushScript, "-RepositoryRoot", Root, "-RefUpdatesFile", refsFile);
        }

        public FixtureProcess RunPowerShell(string script, params string[] arguments) =>
            RunPowerShellWithPath(null, script, arguments);

        private FixtureProcess RunPowerShellWithPath(string? extraPath, string script, params string[] arguments)
        {
            var info = Repository.CreateProcess("pwsh");
            if (extraPath is not null)
                info.Environment["PATH"] = extraPath + Path.PathSeparator + info.Environment["PATH"];
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-File");
            info.ArgumentList.Add(script);
            foreach (var argument in arguments)
                info.ArgumentList.Add(argument);

            return FixtureProcess.Run(info, TestContext.Current.CancellationToken);
        }

        public void CommitAll() => Repository.Commit("Fixture", TestContext.Current.CancellationToken);
        public void Stage(string relativePath, string content) => Repository.Stage(relativePath, content);
        public void Dispose() => Repository.Dispose();
    }
}
