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
        const string buildCommand = "dotnet build $packSolution -c Release --artifacts-path $buildRoot";
        const string packCommand = "dotnet pack $packSolution -c Release --artifacts-path $buildRoot -o $FeedDir --no-build --no-restore";

        var buildIndex = script.IndexOf(buildCommand, StringComparison.Ordinal);
        var packIndex = script.IndexOf(packCommand, StringComparison.Ordinal);

        Assert.True(buildIndex >= 0, $"Missing LocalFeed build command: {buildCommand}");
        Assert.True(packIndex >= 0, $"Missing LocalFeed pack command: {packCommand}");
        Assert.True(buildIndex < packIndex, "LocalFeed must finish its Release build before packing.");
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
        var standardOutput = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var standardError = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(
            process.ExitCode == 0,
            $"E2E script contract failed.{Environment.NewLine}{standardOutput}{Environment.NewLine}{standardError}");
        Assert.Contains(successMarker, standardOutput, StringComparison.Ordinal);
    }
}
