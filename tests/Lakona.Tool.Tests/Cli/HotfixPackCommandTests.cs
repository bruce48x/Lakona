using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Commands.Hotfix;
using Xunit;

namespace Lakona.Tool.Tests.Cli;

public sealed class HotfixPackCommandTests
{
    [Fact]
    public async Task RunAsync_uses_server_build_as_default_output()
    {
        var packager = new FakeProjectPackager();
        var command = new HotfixPackCommand(new FakeTerminal(), packager);

        var exitCode = await command.RunAsync(
            [],
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.NotNull(packager.Request);
        Assert.Equal(LakonaPackageKind.Hotfix, packager.Request.Kind);
        Assert.Equal("Server/Build", packager.Request.OutputDirectory);
        Assert.Equal(
            Path.Combine("Server", "Hotfix", "Server.Hotfix.csproj"),
            packager.Request.HotfixProjectPath);
    }

    [Fact]
    public async Task RunAsync_rejects_manual_package_versions()
    {
        var command = new HotfixPackCommand(new FakeTerminal(), new FakeProjectPackager());

        var exception = await Assert.ThrowsAsync<CliUsageException>(
            () => command.RunAsync(
                ["--version", "manual"],
                TestContext.Current.CancellationToken));

        Assert.Contains("--version", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--outpt", "Packages")]
    [InlineData("--output")]
    [InlineData("--output", "--project")]
    [InlineData("--output", " ")]
    [InlineData("--project", "A", "--project", "B")]
    [InlineData("unexpected")]
    public async Task MalformedPackDoesNotTouchWriter(params string[] args)
    {
        var packager = new FakeProjectPackager();
        await Assert.ThrowsAsync<CliUsageException>(() =>
            new HotfixPackCommand(new FakeTerminal(), packager).RunAsync(args, TestContext.Current.CancellationToken));
        Assert.Null(packager.Request);
    }

    [Theory]
    [InlineData("--root", "X")]
    [InlineData("bundle.zip", "--root")]
    [InlineData("bundle.zip", "--root", "")]
    [InlineData("bundle.zip", "--root", "A", "--root", "B")]
    [InlineData("bundle.zip", "extra")]
    public async Task MalformedInstallStopsBeforeOpeningPackage(params string[] args) =>
        await Assert.ThrowsAsync<CliUsageException>(() =>
            new HotfixInstallCommand(new FakeTerminal()).RunAsync(args, TestContext.Current.CancellationToken));

    [Fact]
    public async Task MissingArchiveIsACommandFailure() =>
        Assert.Equal(1, await new CliApplication(terminal: new FakeTerminal()).RunAsync(
            ["hotfix", "install", Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.zip")], TestContext.Current.CancellationToken));

    private sealed class FakeProjectPackager : ILakonaProjectPackager
    {
        public LakonaPackageRequest? Request { get; private set; }

        public Task<LakonaPackageResult> PackAsync(
            LakonaPackageRequest request,
            IProgress<LakonaPackageProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new LakonaPackageResult(
                request.Kind,
                Path.Combine(request.OutputDirectory!, "Server.Hotfix-Release1-20260730-120000Z.zip"),
                request.RuntimeIdentifier,
                request.Configuration,
                "20260730-120000Z"));
        }
    }

    private sealed class FakeTerminal : ICliTerminal
    {
        public bool IsInputRedirected => true;
        public bool IsOutputRedirected => false;

        public string? ReadLine() => null;

        public void Write(string value)
        {
        }

        public void WriteLine(string value)
        {
        }

        public void WriteErrorLine(string value)
        {
        }
    }
}
