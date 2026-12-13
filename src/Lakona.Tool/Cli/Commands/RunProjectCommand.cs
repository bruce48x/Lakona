using System.ComponentModel;
using System.Diagnostics;
using Lakona.ProjectSystem;

namespace Lakona.Tool.Cli.Commands;

internal sealed class RunProjectCommand(ToolText text)
{
    public async Task<int> RunAsync(string[] args, string projectRoot)
    {
        if (args.Length > 0)
            throw new CliUsageException(text.UnexpectedArgument(args[0]));

        var server = new LakonaProjectInspector().Inspect(projectRoot).ServerPath;
        if (server is null || !File.Exists(Path.Combine(server, "Server.slnx")) ||
            !File.Exists(Path.Combine(server, "App", "Server.App.csproj")))
            throw new CliUsageException(text.RunFromProjectRoot);

        var build = await RunDotNetAsync(server, "build", "Server.slnx").ConfigureAwait(false);
        if (build != 0) return build;
        return await RunDotNetAsync(server, "run", "--project", "App/Server.App.csproj", "--no-build")
            .ConfigureAwait(false);
    }

    private static async Task<int> RunDotNetAsync(string directory, params string[] arguments)
    {
        // Keep the child attached to the terminal for live logs and Ctrl+C.
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new CliUsageException($"dotnet: {ex.Message}");
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }
}
