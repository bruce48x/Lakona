using System.Diagnostics;
using Lakona.ProjectSystem.Packaging.Server;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Execution;

public sealed class ChildCommandTests
{
    [Fact]
    public async Task CancellationBeforeStartLeavesNoProcessSideEffects()
    {
        using var directory = new Scratch();
        var runner = new DotNetCommandRunner("does-not-exist-" + Guid.NewGuid().ToString("N"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(directory.Path, [], new CancellationToken(true)));
    }

    [Fact]
    public async Task CancellationWaitsForExitWhileDrainingBothStreams()
    {
        using var directory = new Scratch();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancel.CancelAfter(TimeSpan.FromSeconds(20));
        var task = new DotNetCommandRunner("pwsh").RunAsync(directory.Path,
            ["-NoProfile", "-NonInteractive", "-Command",
             "[Console]::Out.Write('x'*200000); [Console]::Error.Write('y'*200000); " +
             "[IO.File]::WriteAllText('pid.txt', [string]$PID); Start-Sleep -Seconds 60"], cancel.Token);
        var pidPath = System.IO.Path.Combine(directory.Path, "pid.txt");
        try
        {
            while (!File.Exists(pidPath) && !task.IsCompleted) await Task.Delay(20, cancel.Token);
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(pidPath), System.Globalization.CultureInfo.InvariantCulture));
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(child.HasExited);
        }
        finally
        {
            await cancel.CancelAsync();
            try { await task; } catch (OperationCanceledException) { }
        }
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
