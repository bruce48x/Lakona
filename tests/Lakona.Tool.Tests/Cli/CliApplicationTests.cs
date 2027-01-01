using System.Globalization;
using Xunit;

namespace Lakona.Tool.Tests.Cli;

public sealed class CliApplicationTests
{
    [Theory]
    [InlineData("new")]
    [InlineData("init")]
    [InlineData("client", "add")]
    [InlineData("client", "generate")]
    [InlineData("server", "pack")]
    [InlineData("hotfix", "pack")]
    public async Task InterruptedCommandsReturn130WithoutStartingWork(params string[] arguments)
    {
        var terminal = new FakeTerminal();
        var app = new CliApplication(ToolText.ForCulture(CultureInfo.InvariantCulture), terminal);
        Assert.Equal(130, await app.RunAsync(arguments, new CancellationToken(true)));
    }

    [Fact]
    public async Task Run_RejectsExtraArgumentsAndMissingServerBeforeInvokingTheSdk()
    {
        var text = ToolText.ForCulture(CultureInfo.InvariantCulture);
        var terminal = new FakeTerminal();
        Assert.Equal(1, await new CliApplication(text, terminal).RunAsync(["run", "--unused"], TestContext.Current.CancellationToken));
        Assert.Contains(terminal.Errors, line => line.Contains("--unused", StringComparison.Ordinal));
        var run = new Lakona.Tool.Cli.Commands.RunProjectCommand(text);
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var error = await Assert.ThrowsAsync<CliUsageException>(() => run.RunAsync([], missing));
        Assert.Equal(text.RunFromProjectRoot, error.Message);
    }

    [Fact]
    public async Task ClientCommand_RequiresBothArgumentsAndPreviewsWithoutWriting()
    {
        var terminal = new FakeTerminal();
        var text = ToolText.ForCulture(CultureInfo.InvariantCulture);
        var app = new CliApplication(text, terminal);
        Assert.Equal(1, await app.RunAsync(["client", "add", "--client-engine", "unity"], TestContext.Current.CancellationToken));
        Assert.Equal(1, await app.RunAsync(["client", "add", "--name", "Player"], TestContext.Current.CancellationToken));
        Assert.Equal(1, await app.RunAsync(["client", "add", "--name", "Player", "--client-engine", "unity", "--output", "."], TestContext.Current.CancellationToken));
        Assert.Contains("lakona-tool client list", text.HelpText("test"));
        Assert.Contains("lakona-tool client generate", text.HelpText("test"));
        Assert.Equal(1, await app.RunAsync(["client", "generate", "--name"], TestContext.Current.CancellationToken));
        Assert.Equal(1, await app.RunAsync(["client", "generate", "--overwrite"], TestContext.Current.CancellationToken));
        Assert.Equal(1, await app.RunAsync(["client", "generate", "--output", "Client"], TestContext.Current.CancellationToken));
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var path in new[] { "Client/index.html", "Shared/Shared.csproj", "Server/Server.slnx",
                         "Server/App/Server.App.csproj", "Server/Hotfix/Server.Hotfix.csproj" })
            {
                var file = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "<Project/>");
            }
            var command = new Lakona.Tool.Cli.Commands.ClientCommand(text, terminal);
            Assert.Equal(0, await command.RunAsync(["list"], root.FullName, TestContext.Current.CancellationToken));
            Assert.Contains(terminal.Output, line => line.Contains("Web"));
            var script = Path.Combine(root.FullName, "Client", "lakona.js");
            File.WriteAllText(script, "// my site");
            Assert.Equal(1, await command.RunAsync(["generate"], root.FullName, TestContext.Current.CancellationToken));
            Assert.Equal(1, await command.RunAsync(["generate", "--name", "Client"], root.FullName, TestContext.Current.CancellationToken));
            Assert.Contains(terminal.Errors, line => line.Contains(script) && line.Contains("--overwrite"));
            Assert.Equal("// my site", File.ReadAllText(script));
            Assert.Equal(0, await command.RunAsync(["add", "--client-engine", "unity", "--name", "UnityProject", "--dry-run"], root.FullName, TestContext.Current.CancellationToken));
            Assert.Contains(terminal.Output, line => line.Contains("UnityProject") && line.Contains("Shared.asmdef"));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "UnityProject")));
            Assert.False(File.Exists(Path.Combine(root.FullName, "Shared", "package.json")));
            Assert.Equal(0, await command.RunAsync(["add", "--client-engine", "console", "--name", "Probe"], root.FullName, TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(root.FullName, "Probe", "Client.csproj")));
            Assert.Equal(1, await command.RunAsync(["generate", "--name", "Probe"], root.FullName, TestContext.Current.CancellationToken));
            Assert.Contains(terminal.Errors, error => error.Contains("Probe"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task RunAsync_Version_PrintsToolVersion()
    {
        var terminal = new FakeTerminal();
        var app = new CliApplication(ToolText.ForCulture(CultureInfo.InvariantCulture), terminal);

        var exitCode = await app.RunAsync(["version"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal([ToolVersion.Current], terminal.Output);
        Assert.Empty(terminal.Errors);
    }

    [Fact]
    public async Task RunAsync_Help_PrintsToolVersionAndVersionCommand()
    {
        var terminal = new FakeTerminal();
        var app = new CliApplication(ToolText.ForCulture(CultureInfo.InvariantCulture), terminal);

        var exitCode = await app.RunAsync(["help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        var output = string.Join('\n', terminal.Output);
        Assert.Contains($"Lakona.Tool {ToolVersion.Current}", output, StringComparison.Ordinal);
        Assert.Contains("lakona-tool version", output, StringComparison.Ordinal);
        Assert.Empty(terminal.Errors);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    public void HelpText_ListsAllSupportedCommandsAndOptions(string cultureName)
    {
        var help = ToolText.ForCulture(CultureInfo.GetCultureInfo(cultureName)).HelpText("test");

        var expectedEntries = new[]
        {
            "lakona-tool new",
            "lakona-tool init",
            "lakona-tool run",
            "lakona-tool server pack",
            "lakona-tool hotfix pack",
            "lakona-tool hotfix install",
            "lakona-tool hotfix activate",
            "lakona-tool hotfix status",
            "lakona-tool hotfix rollback",
            "lakona-tool version",
            "--version",
            "--help",
            "-h",
            "--name",
            "--client-engine",
            "--client-engine-version",
            "--transport",
            "--serializer",
            "--membership-provider",
            "--nugetforunity-source",
            "--deploy-profile",
            "--runtime",
            "--configuration",
            "--output",
            "--project",
            "--hotfix-project",
            "--root",
            "--server",
            "--expected-current-version",
            "embedded",
            "compose",
            "1.6.7",
            "4.6",
            "https://github.com/bruce48x/Lakona/blob/main/docs/configuration.md"
        };

        foreach (var entry in expectedEntries)
        {
            Assert.Contains(entry, help, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunAsync_NestedHelpRequests_PrintCompleteHelp()
    {
        var requests = new[]
        {
            new[] { "new", "--help" },
            new[] { "server", "--help" },
            new[] { "server", "pack", "--help" },
            new[] { "hotfix", "--help" },
            new[] { "hotfix", "activate", "--help" }
        };

        foreach (var request in requests)
        {
            var terminal = new FakeTerminal();
            var app = new CliApplication(ToolText.ForCulture(CultureInfo.InvariantCulture), terminal);

            var exitCode = await app.RunAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(0, exitCode);
            Assert.Contains(
                terminal.Output,
                line => line.Contains("lakona-tool hotfix rollback", StringComparison.Ordinal));
            Assert.Empty(terminal.Errors);
        }
    }

    [Theory]
    [InlineData("version", false)]
    [InlineData("--version", false)]
    [InlineData("help", false)]
    [InlineData("--help", false)]
    [InlineData("-h", false)]
    [InlineData("new", true)]
    public void ShouldPrintBanner_SuppressesBannerForMetadataCommands(string command, bool expected)
    {
        Assert.Equal(expected, CliProgramBrandPolicy.ShouldPrintBanner([command]));
    }

    [Fact]
    public void ShouldPrintBanner_SuppressesBannerForNestedHelp()
    {
        Assert.False(CliProgramBrandPolicy.ShouldPrintBanner(["server", "--help"]));
        Assert.False(CliProgramBrandPolicy.ShouldPrintBanner(["hotfix", "pack", "-h"]));
    }

    private sealed class FakeTerminal : ICliTerminal
    {
        public bool IsInputRedirected => true;
        public bool IsOutputRedirected => false;
        public List<string> Output { get; } = [];
        public List<string> Errors { get; } = [];

        public string? ReadLine() => null;

        public void Write(string value)
        {
            Output.Add(value);
        }

        public void WriteLine(string value)
        {
            Output.Add(value);
        }

        public void WriteErrorLine(string value)
        {
            Errors.Add(value);
        }
    }
}
