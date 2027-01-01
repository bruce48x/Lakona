using System.Diagnostics;
using Lakona.ProjectSystem.Generation.Execution;

namespace Lakona.ProjectSystem.Generation.Infrastructure;

internal sealed class GitCommandRunner : IGitCommandRunner
{
    public async Task<GitCommandResult> RunAsync(
        string workingDirectory,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        cancellationToken.ThrowIfCancellationRequested();
        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new GitCommandResult(-1, "", $"Failed to start git: {ex.Message}");
        }

        if (process is null)
        {
            return new GitCommandResult(-1, "", "Failed to start git process.");
        }

        using (process)
        {
            var (output, error) = await ChildCommand.CaptureAsync(process, cancellationToken).ConfigureAwait(false);
            return new GitCommandResult(process.ExitCode, output.TrimEnd(), error.TrimEnd());
        }
    }
}
