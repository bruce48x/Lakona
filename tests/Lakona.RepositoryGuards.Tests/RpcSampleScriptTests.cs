using System.Diagnostics;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class RpcSampleScriptTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 23)]
    public void Builds_and_foreground_runs_never_take_ownership_of_existing_servers(bool run, bool skipBuild, int serverExit)
    {
        using var sample = new TemporaryDirectory();
        const string server = "samples/Rpc.Unity.MemoryPack.Tcp/Server/Server";
        sample.WriteFile(server + "/Server.csproj", "");
        sample.WriteFile(server + "/bin/Debug/net10.0/Samples.Server.dll", "");
        sample.WriteFile("samples/Rpc.Unity.MemoryPack.Tcp/Shared/sample.cs", "");
        sample.WriteFile("scripts/rpc/sample.ps1", File.ReadAllText(
            Path.Combine(RepositoryRoot.Find(), "scripts", "rpc", "sample.ps1")));

        // Do not call the OS process table even when exercising the old implementation.
        sample.WriteFile("invoke.ps1", """
            function Get-CimInstance {
                Write-Host 'enumerated'
                [pscustomobject]@{ ProcessId = 11; CommandLine = 'dotnet other-clone/Samples.Server.dll' }
                [pscustomobject]@{ ProcessId = 12; CommandLine = 'dotnet Websocket/Samples.Server.dll' }
                [pscustomobject]@{ ProcessId = 12; CommandLine = 'dotnet unrelated.exe' }
            }
            function Get-Process { Write-Host 'enumerated' }
            function Stop-Process { Write-Host "stop requested $args" }
            function dotnet {
                Write-Host "invoked $args"
                $global:LASTEXITCODE = if ($args[0] -eq 'build') { 0 } else { [int]$env:SERVER_EXIT }
            }
            & ./scripts/rpc/sample.ps1 -Run:($env:RUN_SERVER -eq 'True') -SkipBuild:($env:SKIP_BUILD -eq 'True') -Port 23456
            exit $LASTEXITCODE
            """);
        var command = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = sample.Root,
            ArgumentList = { "-NoProfile", "-File", "invoke.ps1" }
        };
        command.Environment["RUN_SERVER"] = run.ToString();
        command.Environment["SKIP_BUILD"] = skipBuild.ToString();
        command.Environment["SERVER_EXIT"] = serverExit.ToString();
        var result = FixtureProcess.Run(command, TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == serverExit, result.StandardError + result.StandardOutput);
        Assert.DoesNotContain("port is in use", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stop requested", result.StandardOutput);
        Assert.DoesNotContain("enumerated", result.StandardOutput);
        Assert.Equal(!skipBuild, result.StandardOutput.Contains("invoked build ", StringComparison.Ordinal));
        Assert.Equal(run, result.StandardOutput.Contains("Samples.Server.dll 23456", StringComparison.Ordinal));
    }
}
