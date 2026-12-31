using System.Text.Json;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.GitHooks;

public sealed partial class VersionGuardCommandTests
{
    private const string Pointer = "artifacts/version-guard/current.json";

    private static string CurrentDirectory(TemporaryGitRepository repository)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repository.Root, Pointer)));
        var id = json.RootElement.GetProperty("BuildId").GetString();
        Assert.True(Guid.TryParseExact(id, "N", out _));
        return $"artifacts/version-guard/versions/{id}";
    }

    [Fact]
    public void Only_verified_output_of_this_preparation_can_replace_the_pointer()
    {
        using var repository = CreateRepository();
        Prepare(repository);
        var pointer = Path.Combine(repository.Root, Pointer);
        var before = File.ReadAllText(pointer);

        foreach (var fault in new[] { "empty", "old", "broken", "edit" })
        {
            var failure = Intercept(repository, fault, TestContext.Current.CancellationToken);
            Assert.True(failure.ExitCode == 2, failure.StandardOutput + failure.StandardError);
            Assert.Equal(before, File.ReadAllText(pointer));
            if (fault == "old") Assert.Contains("identity", failure.StandardError);
            if (fault == "broken") Assert.Contains("self-check", failure.StandardError);
            if (fault == "edit") Assert.Contains("changed during preparation", failure.StandardError);
        }

        // The pointer survived, but the edited source must prevent using the old program.
        Assert.Contains("stale", Run(repository, Host, "-Mode", "staged").StandardError);
        Assert.Empty(Directory.GetDirectories(Path.Combine(repository.Root, "artifacts/version-guard/staging")));
    }

    [Fact]
    public async Task Concurrent_preparation_and_cancellation_preserve_in_flight_readers()
    {
        using var repository = CreateRepository();
        Prepare(repository);
        var first = CurrentDirectory(repository);
        var dll = Path.Combine(repository.Root, first, "Lakona.VersionGuard.dll");
        var original = File.ReadAllBytes(dll);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var interrupted = Task.Run(() => Intercept(repository, "cancel", stop.Token), stop.Token);
            try { await WaitForGate("cancel", interrupted); }
            finally
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
            }
        }

        Assert.Equal(first, CurrentDirectory(repository));
        var reader = Task.Run(() => Intercept(repository, "reader", token), token);
        var writer = Task.Run(() => Intercept(repository, "writer", token), token);
        try
        {
            await WaitForGate("reader", reader);
            await WaitForGate("writer", writer);
            var competing = Run(repository, Host, "-Prepare");
            Assert.Equal(2, competing.ExitCode);
            Assert.Contains("lock", competing.StandardError);
            Assert.Equal(first, CurrentDirectory(repository));
            repository.WriteFile("writer.resume", "");
            Succeeded(await writer);
            Assert.NotEqual(first, CurrentDirectory(repository));
            Assert.Equal(original, File.ReadAllBytes(dll));
            repository.WriteFile("reader.resume", "");
            Succeeded(await reader);
            Succeeded(Run(repository, Host, "-Mode", "staged"));
        }
        finally
        {
            deadline.Cancel();
            try { await Task.WhenAll(reader, writer); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }

        async Task WaitForGate(string name, Task<FixtureProcess> process)
        {
            while (!File.Exists(Path.Combine(repository.Root, name + ".paused")))
            {
                if (process.IsCompleted)
                    Assert.Fail($"Exited before reaching {name}: {await process}");
                await Task.Delay(30, token);
            }
        }
    }

    private static void Prepare(TemporaryGitRepository repository) =>
        Succeeded(Run(repository, Host, "-Prepare"));

    private static void Succeeded(FixtureProcess result) =>
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);

    // Intercept only the child dotnet boundary. The reader waits after selecting a version,
    // and the writer pauses after building but before the real self-check and rename.
    private static FixtureProcess Intercept(TemporaryGitRepository repository, string scenario, CancellationToken token)
    {
        var start = repository.CreateProcess("pwsh");
        start.Environment["SCENARIO"] = scenario;
        start.Environment["PREVIOUS"] = CurrentDirectory(repository);
        start.Environment["ArtifactsPivots"] = "alternate-output";
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("""
            $real = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
            function dotnet {
                $mode = $env:SCENARIO
                if ($args[0] -eq 'build' -and $mode -in 'empty','old','broken','cancel') {
                    if ($mode -eq 'cancel') {
                        New-Item cancel.paused | Out-Null
                        Start-Sleep -Seconds 120
                    }
                    if ($mode -ne 'empty') {
                        $target = $args[[array]::IndexOf($args, '--output') + 1]
                        Copy-Item -LiteralPath $env:PREVIOUS -Destination $target -Recurse
                        if ($mode -eq 'broken') { Set-Content -LiteralPath "$target/Lakona.VersionGuard.dll" "broken" }
                    }
                    $global:LASTEXITCODE = 0
                    return
                }
                if ($args[0] -ne 'build' -and $mode -in 'reader','writer') {
                    New-Item "$mode.paused" | Out-Null
                    while (!(Test-Path "$mode.resume")) { Start-Sleep -Milliseconds 40 }
                }
                & $real @args
                $global:LASTEXITCODE = $LASTEXITCODE
                if ($mode -eq 'edit' -and $args[1] -eq '--self-check') {
                    Set-Content scripts/Lakona.VersionGuard/Added.cs '// changed during preparation'
                }
            }
            if ($env:SCENARIO -eq 'reader') { & ./scripts/git/version-guard.ps1 -Mode staged }
            else { & ./scripts/git/version-guard.ps1 -Prepare }
            exit $LASTEXITCODE
            """);
        return FixtureProcess.Run(start, token);
    }
}
