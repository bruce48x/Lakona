using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Options;

namespace Lakona.Tool.Cli.Commands.Hotfix;

internal sealed class HotfixPackCommand
{
    private readonly ICliTerminal terminal;
    private readonly ILakonaProjectPackager packager;

    public HotfixPackCommand(
        ICliTerminal terminal,
        ILakonaProjectPackager? packager = null)
    {
        this.terminal = terminal;
        this.packager = packager ?? new LakonaProjectPackager(typeof(HotfixPackCommand).Assembly);
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var options = CommandValues.Parse("hotfix pack", args, "--project", "--output", "--configuration");
        var project = options.GetValueOrDefault("--project") ?? Path.Combine("Server", "Hotfix", "Server.Hotfix.csproj");
        var output = options.GetValueOrDefault("--output") ?? "Server/Build";
        var configuration = options.GetValueOrDefault("--configuration") ?? "Release";

        var result = await packager.PackAsync(
            new LakonaPackageRequest(
                Directory.GetCurrentDirectory(),
                LakonaPackageKind.Hotfix,
                Configuration: configuration,
                OutputDirectory: output,
                HotfixProjectPath: project),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        terminal.WriteLine($"Packed hotfix {result.ArtifactPath}.");
        return 0;
    }
}
