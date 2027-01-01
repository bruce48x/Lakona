using System.Diagnostics;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class E2eScriptRepositoryTests
{
    [Fact]
    public void LocalFeed_builds_release_outputs_before_packing_without_rebuilding()
    {
        var repositoryRoot = RepositoryRoot.Find();
        var script = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", "nuget", "ReleaseCandidates.ps1"));
        Assert.Contains("'build', $packSolution, '-c', 'Release', '--artifacts-path', $buildRoot", script, StringComparison.Ordinal);
        Assert.Contains("'pack', $packSolution, '-c', 'Release', '--artifacts-path', $buildRoot", script, StringComparison.Ordinal);
        Assert.Contains("'--no-build', '--no-restore'", script, StringComparison.Ordinal);
        Assert.Contains("foreach ($command in $build, $pack)", script, StringComparison.Ordinal);
        Assert.Contains(
            "SelectNodes(\"/Project/ItemGroup/PackageInputProject\")",
            script,
            StringComparison.Ordinal);
        foreach (var entry in new[] { "run-e2e.ps1", "game/ci/verify-lakona-tool-godot.ps1" })
        {
            var runner = File.ReadAllText(Path.Combine(repositoryRoot, "scripts", entry));
            Assert.Contains("New-LakonaCandidateFeed", runner, StringComparison.Ordinal);
            Assert.Contains("Install-LakonaCandidateTool", runner, StringComparison.Ordinal);
            Assert.Contains("Assert-LakonaCandidateRestore", runner, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("test-lakona-e2e-script.ps1", "Lakona scaffold E2E script contract: PASS")]
    [InlineData("test-logged-process.ps1", "Logged process contract: PASS")]
    [InlineData("test-release-candidates.ps1", "Lakona candidate contract: PASS")]
    [InlineData("test-e2e-client-dependencies.ps1", "E2E client dependency contract: PASS")]
    [InlineData("test-agar-single-node-script.ps1", "Agar single-node script contract: PASS")]
    [InlineData("test-agar-three-node-script.ps1", "Agar three-node script contract: PASS")]
    [InlineData("test-agar-server-ctl-script.ps1", "Game.Unity.Agar server control contract: PASS")]
    [InlineData("test-game-godot-chat-e2e-script.ps1", "Game.Godot.Chat E2E script contract: PASS")]
    [InlineData("test-docs-consistency.ps1", "Documentation consistency contract: PASS")]
    public async Task E2e_script_contracts(string scriptName, string successMarker)
    {
        var repositoryRoot = RepositoryRoot.Find();
        var contractScript = Path.Combine(
            repositoryRoot,
            "tests",
            "Scripts",
            scriptName);
        var startInfo = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(contractScript);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start pwsh.");
        // The streams must remain readable while cancellation stops the process tree.
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var completion = Task.WhenAll(process.WaitForExitAsync(CancellationToken.None), output, error);
        try
        {
            await completion.WaitAsync(TimeSpan.FromMinutes(3), TestContext.Current.CancellationToken);
        }
        catch (Exception failure) when (failure is TimeoutException or OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
                await completion.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException($"Failed to clean up {scriptName}.", failure, cleanup);
            }
            throw;
        }

        var standardOutput = await output;
        var standardError = await error;

        Assert.True(
            process.ExitCode == 0,
            $"E2E script contract failed.{Environment.NewLine}{standardOutput}{Environment.NewLine}{standardError}");
        Assert.Contains(successMarker, standardOutput, StringComparison.Ordinal);
    }
}
