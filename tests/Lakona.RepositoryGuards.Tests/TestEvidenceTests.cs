using System.Diagnostics;
using System.Xml.Linq;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class TestEvidenceTests
{
    private const string Assembly = "Lakona.Game.Cluster.Tests.dll";
    private const string Memory = "Lakona.Game.Cluster.Tests.InMemoryMembershipTableTests.";
    private const string Redis = "Lakona.Game.Cluster.Tests.RedisMembershipTableTests.";
    private const string First = "NewTableStartsEmptyAtVersionZeroWithoutABuildTag";
    private const string Second = "ConcurrentAllocationsReturnDistinctGenerations";
    private const string Theory = "StructuralUpdatesPreserveTheStoredHeartbeat(kind: \"vote\")";

    [Fact]
    public void Every_required_provider_must_run_the_shared_cases_including_theory_rows()
    {
        using var fixture = new TemporaryDirectory();
        var shared = new[] { First, Second, Theory };
        fixture.WriteFile("memory.trx", Report(shared.Select(name => (Memory + name, "Passed"))));
        var actual = shared.Select(name => (Redis + name, "Passed")).ToArray();
        fixture.WriteFile("actual.trx", Report(actual));
        var passed = Check(fixture, "Redis");
        Assert.True(passed.ExitCode == 0, passed.StandardError);

        fixture.WriteFile("actual.trx", Report([actual[0], actual[1], (Redis + "Unrelated", "Passed")]));
        var incomplete = Check(fixture, "Redis");
        Assert.NotEqual(0, incomplete.ExitCode);
        Assert.Contains("Missing shared contract case", incomplete.StandardError);
    }

    [Fact]
    public void Runtime_permission_checks_require_both_databases()
    {
        using var fixture = new TemporaryDirectory();
        const string tests = "Lakona.Game.Cluster.Tests.MembershipPermissionTests.";
        var postgres = (tests + "PostgreSQL_runtime_grants", "Passed");
        var mysql = (tests + "MySQL_runtime_grants", "Passed");
        fixture.WriteFile("actual.trx", Report([postgres, mysql]));
        var passed = Check(fixture, "MembershipPermissions");
        Assert.True(passed.ExitCode == 0, passed.StandardError);
        fixture.WriteFile("actual.trx", Report([postgres]));
        Assert.NotEqual(0, Check(fixture, "MembershipPermissions").ExitCode);
        fixture.WriteFile("actual.trx", Report([mysql]));
        Assert.NotEqual(0, Check(fixture, "MembershipPermissions").ExitCode);
    }

    [Fact]
    public void Local_optional_skips_cannot_satisfy_a_required_suite()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("actual.trx", Report([(Redis + "LocalLogic", "Passed"), (Redis + First, "NotExecuted")]));
        var optional = Check(fixture, "Project");
        Assert.True(optional.ExitCode == 0, optional.StandardError);
        var required = Check(fixture, "Redis");
        Assert.NotEqual(0, required.ExitCode);
        Assert.Contains("NotExecuted", required.StandardError);
    }

    [Theory]
    [InlineData("missing", "Missing TRX")]
    [InlineData("empty", "No tests passed")]
    [InlineData("skipped", "No tests passed")]
    [InlineData("aborted", "Incomplete test run")]
    [InlineData("wrong-source", "Unexpected test identity")]
    [InlineData("failed", "reported Failed")]
    public void Exit_zero_is_not_sufficient_evidence(string mode, string error)
    {
        using var fixture = new TemporaryDirectory();
        var outcome = mode switch { "skipped" => "NotExecuted", "failed" => "Failed", _ => "Passed" };
        if (mode != "missing")
            fixture.WriteFile("actual.trx", Report(mode == "empty" ? [] : [(Redis + First, outcome)],
                mode == "aborted" ? "Aborted" : "Completed", mode == "wrong-source" ? "Other.dll" : Assembly));
        var result = Check(fixture, "Project");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(error, result.StandardError);
    }

    [Fact]
    public void The_runner_cannot_reuse_a_previous_report_when_a_filter_returns_no_tests()
    {
        using var fixture = new TemporaryDirectory();
        fixture.WriteFile("old.trx", Report([(Redis + First, "Passed")]));
        fixture.WriteFile("invoke.ps1", """
            $ErrorActionPreference = 'Stop'
            function dotnet { $global:LASTEXITCODE = 0 }
            & $env:RUNNER -Project Lakona.Game.Cluster.Tests.csproj -ResultsDirectory $PWD
            """);
        var result = Run(fixture);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Missing TRX", result.StandardError);
    }

    [Fact]
    public void The_repository_runner_only_builds_the_five_non_test_projects()
    {
        using var fixture = new TemporaryDirectory();
        var fixtures = new[]
        {
            "Lakona.Game.ProcessTests.App", "Lakona.Game.ProcessTests.Hotfix",
            "Lakona.Game.Testing.Fixtures.App", "Lakona.Game.Testing.Fixtures.Hotfix",
            "Lakona.Hub.Installation.Fixture"
        };
        foreach (var project in fixtures.Append("Lakona.Game.Cluster.Tests"))
            fixture.WriteFile($"tests/{project}/{project}.csproj", "<Project />");
        fixture.WriteFile("passed.trx", Report([(Redis + First, "Passed")]));
        fixture.WriteFile("invoke.ps1", """
            $ErrorActionPreference = 'Stop'
            function dotnet {
                $global:LASTEXITCODE = 0
                if ($args[0] -eq 'build') { Write-Host 'built once'; return }
                if ($args[0] -ne 'test' -or $args -notcontains '--no-build') { throw 'unexpected command' }
                Write-Host "tested $([IO.Path]::GetFileName($args[1]))"
                $output = $args[$args.IndexOf('--results-directory') + 1]
                $file = ($args -like 'trx;LogFileName=*') -replace '^trx;LogFileName=', ''
                [void](New-Item -ItemType Directory -Path $output -Force)
                Copy-Item -LiteralPath 'passed.trx' -Destination (Join-Path $output $file[0])
            }
            & (Join-Path (Split-Path $env:RUNNER) '../test.ps1') -RepositoryRoot $PWD -Configuration Release
            """);
        var result = Run(fixture);
        Assert.True(result.ExitCode == 0, result.StandardError + result.StandardOutput);
        Assert.Contains("built once", result.StandardOutput);
        Assert.Contains("tested Lakona.Game.Cluster.Tests.csproj", result.StandardOutput);
        Assert.Equal(1, result.StandardOutput.Split("tested ").Length - 1);
    }

    private static FixtureProcess Check(TemporaryDirectory fixture, string suite)
    {
        fixture.WriteFile("invoke.ps1", """
            $ErrorActionPreference = 'Stop'
            . (Join-Path (Split-Path $env:RUNNER) 'TestEvidence.ps1')
            try {
                Assert-LakonaTestRun -Result "$PWD/actual.trx" -Assembly 'Lakona.Game.Cluster.Tests.dll' -Suite $env:SUITE -ContractResult "$PWD/memory.trx"
            } catch {
                [Console]::Error.WriteLine($_.Exception.Message)
                exit 1
            }
            """);
        return Run(fixture, suite);
    }

    private static FixtureProcess Run(TemporaryDirectory fixture, string suite = "Project")
    {
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = fixture.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-File", "invoke.ps1" }
        };
        start.Environment["SUITE"] = suite;
        start.Environment["RUNNER"] = Path.Combine(RepositoryRoot.Find(), "scripts/testing/Invoke-TestSuite.ps1");
        return FixtureProcess.Run(start, TestContext.Current.CancellationToken);
    }

    private static string Report(IEnumerable<(string Name, string Outcome)> cases,
        string summary = "Completed", string assembly = Assembly)
    {
        var definitions = new XElement("TestDefinitions");
        var results = new XElement("Results");
        foreach (var (name, outcome) in cases)
        {
            var id = Guid.NewGuid();
            var execution = Guid.NewGuid();
            var method = name.Split('(')[0];
            var offset = method.LastIndexOf('.');
            definitions.Add(new XElement("UnitTest", new XAttribute("id", id),
                new XElement("Execution", new XAttribute("id", execution)),
                new XElement("TestMethod", new XAttribute("codeBase", "/out/" + assembly),
                    new XAttribute("className", method[..offset]), new XAttribute("name", method[(offset + 1)..]))));
            results.Add(new XElement("UnitTestResult", new XAttribute("executionId", execution),
                new XAttribute("testId", id), new XAttribute("testName", name), new XAttribute("outcome", outcome)));
        }
        return new XElement("TestRun", definitions, results, new XElement("ResultSummary",
            new XAttribute("outcome", summary), new XElement("Counters", new XAttribute("notExecuted", 0)))).ToString();
    }
}
