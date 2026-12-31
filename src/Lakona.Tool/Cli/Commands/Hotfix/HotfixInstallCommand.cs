using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Options;

namespace Lakona.Tool.Cli.Commands.Hotfix;

internal sealed class HotfixInstallCommand
{
    private readonly ICliTerminal terminal;

    public HotfixInstallCommand(ICliTerminal terminal)
    {
        this.terminal = terminal;
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            throw new CliUsageException("Missing hotfix package path.");
        }

        var root = CommandValues.Parse("hotfix install", args.AsSpan(1), "--root").GetValueOrDefault("--root") ?? "hotfix";
        var version = await new LakonaHotfixPackageInstaller()
            .InstallAsync(args[0], root, cancellationToken)
            .ConfigureAwait(false);
        terminal.WriteLine($"Installed hotfix {version}.");
        return 0;
    }
}
