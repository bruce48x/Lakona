using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Options;

namespace Lakona.Tool.Cli.Commands.Server;

internal sealed class ServerPackCommand
{
    private const string DefaultProjectPath = "Server/App/Server.App.csproj";
    private const string DefaultHotfixProjectPath = "Server/Hotfix/Server.Hotfix.csproj";
    private const string DefaultOutputDirectory = "Server/Build";

    private readonly ICliTerminal terminal;
    private readonly ILakonaProjectPackager packager;

    public ServerPackCommand(ICliTerminal terminal, ILakonaProjectPackager? packager = null)
    {
        this.terminal = terminal;
        this.packager = packager ?? new LakonaProjectPackager(typeof(ServerPackCommand).Assembly);
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var request = Parse(args);
        var result = await packager.PackAsync(
            request,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        terminal.WriteLine($"Packed server {result.ArtifactPath}.");
        return 0;
    }

    private static LakonaPackageRequest Parse(string[] args)
    {
        var options = CommandValues.Parse("server pack", args,
            "--project", "--hotfix-project", "--output", "--configuration", "--runtime");
        var runtime = options.GetValueOrDefault("--runtime") ?? throw new CliUsageException("Missing required --runtime option.");
        var project = options.GetValueOrDefault("--project") ?? DefaultProjectPath;
        var hotfixProject = options.GetValueOrDefault("--hotfix-project") ?? DefaultHotfixProjectPath;
        var output = options.GetValueOrDefault("--output") ?? DefaultOutputDirectory;
        var configuration = options.GetValueOrDefault("--configuration") ?? "Release";

        return new LakonaPackageRequest(
            Directory.GetCurrentDirectory(),
            LakonaPackageKind.Server,
            runtime,
            configuration,
            output,
            ServerProjectPath: project,
            HotfixProjectPath: hotfixProject);
    }
}
