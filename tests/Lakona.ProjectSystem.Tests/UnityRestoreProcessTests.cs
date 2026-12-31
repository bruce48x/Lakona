using System.Diagnostics;
using System.Text.Json;
using Xunit;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Execution;
using Lakona.ProjectSystem.Generation.Planning;

namespace Lakona.ProjectSystem.Tests;

public sealed class UnityRestoreProcessTests
{
    [Theory]
    [InlineData(3, ".NETStandard,Version=v2.1")]
    [InlineData(4, "netstandard2.1")]
    public void Resolved_packages_use_the_single_restore_target_and_find_archives_in_fallback_folders(
        int version, string targetName)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var cache = folder.CreateSubdirectory("cache");
            var path = cache.CreateSubdirectory("sample/1.2.3");
            var archive = Path.Combine(path.FullName, "sample.1.2.3.nupkg");
            File.WriteAllBytes(archive, [12]);
            var assets = JsonSerializer.SerializeToElement(new
            {
                version,
                packageFolders = new Dictionary<string, object> { [folder.FullName] = new(), [cache.FullName] = new() },
                libraries = new Dictionary<string, object> { ["Sample/1.2.3"] = new { path = "sample/1.2.3" } },
                targets = new Dictionary<string, object>
                {
                    [targetName] = new Dictionary<string, object>
                    {
                        ["Sample/1.2.3"] = new { type = "package" },
                        ["App/1.0.0"] = new { type = "project" }
                    }
                }
            });

            var selected = Assert.Single(UnityPackageResolver.ReadPackages(assets));
            Assert.Equal("Sample", selected.Id);
            Assert.Equal("1.2.3", selected.Version);
            File.Delete(archive);
            using var snapshot = selected.OpenArchive();
            Assert.Equal(12, snapshot.ReadByte());
            var error = Assert.Throws<LakonaProjectCreationException>(() => UnityPackageResolver.ReadPackages(assets));
            Assert.Contains("Sample/1.2.3", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("{}", "targets")]
    [InlineData("""{"targets":[]}""", "targets")]
    [InlineData("""{"targets":{}}""", "found 0")]
    [InlineData("""{"targets":{"netstandard2.1":null}}""", "netstandard2.1")]
    [InlineData("""{"targets":{"netstandard2.1":{},"net10.0":{}}}""", "netstandard2.1, net10.0")]
    public void Invalid_restore_targets_report_the_problem(string json, string detail)
    {
        using var assets = JsonDocument.Parse(json);
        var error = Assert.Throws<LakonaProjectCreationException>(() => UnityPackageResolver.ReadPackages(assets.RootElement));
        Assert.Contains("project.assets.json", error.Message, StringComparison.Ordinal);
        Assert.Contains(detail, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unity_package_verification_requires_matching_metadata_and_a_nonempty_runtime_assembly()
    {
        const string manifest = """<packages><package id="Lakona.Rpc.Client" version="1.2.3" /></packages>""";
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var package = root.CreateSubdirectory("Lakona.Rpc.Client.1.2.3");
            var metadata = Path.Combine(package.FullName, "Lakona.Rpc.Client.nuspec");
            var dll = Path.Combine(package.FullName, "Lakona.Rpc.Client.dll");
            File.WriteAllText(metadata, "<package><metadata><id>Lakona.Rpc.Client</id><version>0.1.0</version></metadata></package>");
            var selected = UnityPackageVerificationTests.PackageWithRuntime("Lakona.Rpc.Client", "1.2.3", [1]);
            void Verify() => UnityDependencyRestorer.VerifyPackages(manifest, root.FullName, [selected]);
            Assert.Throws<LakonaProjectCreationException>(Verify);
            File.WriteAllText(metadata, File.ReadAllText(metadata).Replace("0.1.0", "1.2.3"));
            File.WriteAllBytes(dll, []);
            Assert.Throws<LakonaProjectCreationException>(Verify);
            File.WriteAllBytes(dll, [1]);
            Verify();
            File.WriteAllBytes(dll, [2]);
            Assert.Throws<LakonaProjectCreationException>(Verify);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_restore_stops_editor_cleans_workspace_and_terminates_child(bool timeout)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        readiness.CancelAfter(TimeSpan.FromSeconds(30));
        string root = "";
        Process? editor = null;
        Process? child = null;
        var restorer = new UnityDependencyRestorer(info =>
        {
            root = info.ArgumentList[info.ArgumentList.IndexOf("-projectPath") + 1];
            Assert.Equal(Path.Combine(root, "nuget-cache"), info.Environment["NuGetCachePath"]);
            var start = PowerShell("""
                $p = [Diagnostics.Process]::Start((Get-Process -Id $PID).Path, '-NoProfile -Command Start-Sleep 120')
                [IO.File]::WriteAllText('child.tmp', $p.Id.ToString())
                [IO.File]::Move('child.tmp', 'child.ready')
                Start-Sleep 120
                """);
            start.WorkingDirectory = root;
            var process = Process.Start(start)!;
            editor = Process.GetProcessById(process.Id);
            return process;
        }, timeout ? TimeSpan.FromSeconds(8) : TimeSpan.FromMinutes(2));
        var plan = new GenerationPlan("", [
            new("Client/ProjectSettings/ProjectVersion.txt", ""),
            new("Client/Assets/packages.config", "<packages/>"),
            new("Client/Assets/NuGet.config", "<configuration/>")
        ], [], []);
        var restore = restorer.RestoreAsync(plan, new UnityRestoreInputs(new UnityEditorInstallation("test-editor", "", null), []), cancel.Token);
        try
        {
            var ready = Path.Combine(root, "child.ready");
            while (!File.Exists(ready))
            {
                if (restore.IsCompleted) await restore;
                await Task.Delay(25, readiness.Token);
            }
            child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(ready, readiness.Token)));
            if (timeout)
                Assert.Contains("timed out", (await Assert.ThrowsAsync<LakonaProjectCreationException>(() => restore)).Message);
            else
            {
                cancel.Cancel();
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore);
                Assert.Equal(cancel.Token, error.CancellationToken);
            }
            Assert.True(editor!.HasExited);
            Assert.False(Directory.Exists(root));

            // Kill(entireProcessTree: true) requests descendant termination, but waiting
            // for the editor does not wait for its children. On Unix a killed grandchild
            // may also remain visible until its new parent reaps it.
            using var childExit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            childExit.CancelAfter(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(childExit.Token);
            Assert.True(child.HasExited);
        }
        finally
        {
            cancel.Cancel();
            foreach (var process in new[] { editor, child })
            {
                if (process is null) continue;
                using (process)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await process.WaitForExitAsync(cleanup.Token);
                }
            }
        }
    }

    [Fact]
    public async Task Stop_accepts_an_editor_that_already_exited()
    {
        using var process = Process.Start(PowerShell("exit 0"))!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        await UnityDependencyRestorer.StopEditorAsync(process, "test-workspace");
    }

    private static ProcessStartInfo PowerShell(string command) => new("pwsh")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command }
    };
}
