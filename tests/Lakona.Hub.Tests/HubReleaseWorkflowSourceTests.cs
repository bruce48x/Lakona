using Xunit;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Lakona.Hub.Tests;

public sealed class HubReleaseWorkflowSourceTests
{
    [Fact]
    public void Workflow_PublishesSlimAppOnlyPackagesAndReleaseManifest()
    {
        var root = FindRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-hub.yml"));
        var packager = File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubRelease.ps1"));
        var windowsPackager = File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubUserSetup.ps1"));
        var macPackager = File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubMacPackage.ps1"));
        var linuxPackager = File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubLinuxPackages.ps1"));
        var linuxPackageConfig = File.ReadAllText(Path.Combine(root, "scripts", "hub", "linux", "nfpm.yaml"));
        var linuxDesktopEntry = File.ReadAllText(Path.Combine(root, "scripts", "hub", "linux", "dev.lakona.hub.desktop"));
        var linuxCacheUpdater = File.ReadAllText(Path.Combine(root, "scripts", "hub", "linux", "update-desktop-caches.sh"));
        var project = File.ReadAllText(Path.Combine(root, "src", "Lakona.Hub", "Lakona.Hub.csproj"));

        var checkoutCount = workflow.Split("uses: actions/checkout@v5", StringSplitOptions.None).Length - 1;
        var lfsCheckoutCount = workflow.Split("lfs: true", StringSplitOptions.None).Length - 1;
        Assert.Equal(checkoutCount, lfsCheckoutCount);
        Assert.Contains("win-x64", workflow, StringComparison.Ordinal);
        Assert.Contains("linux-x64", workflow, StringComparison.Ordinal);
        Assert.Contains("osx-x64", workflow, StringComparison.Ordinal);
        Assert.Contains("osx-arm64", workflow, StringComparison.Ordinal);
        Assert.Contains("--self-contained true", workflow, StringComparison.Ordinal);
        Assert.Contains("Publish NativeAOT app with analysis warnings as errors", workflow, StringComparison.Ordinal);
        Assert.Contains("-p:ILLinkTreatWarningsAsErrors=true", workflow, StringComparison.Ordinal);
        Assert.Contains("-p:SuppressTrimAnalysisWarnings=false", workflow, StringComparison.Ordinal);
        Assert.Contains("windows-latest", workflow, StringComparison.Ordinal);
        Assert.Contains("ubuntu-22.04", workflow, StringComparison.Ordinal);
        Assert.Contains("macos-15-intel", workflow, StringComparison.Ordinal);
        Assert.Contains("macos-15", workflow, StringComparison.Ordinal);
        Assert.Contains("--aot-smoke-test", workflow, StringComparison.Ordinal);
        Assert.Contains("Start-Process", workflow, StringComparison.Ordinal);
        Assert.Contains("-Wait", workflow, StringComparison.Ordinal);
        Assert.Contains("$process.ExitCode", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("Add private .NET 10 SDK", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("DOTNET_SDK_VERSION", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet-install", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet/dotnet", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet/dotnet.exe", windowsPackager, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet/dotnet", macPackager, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet/dotnet", linuxPackager, StringComparison.Ordinal);
        Assert.Contains("-Filter '*.pdb'", workflow, StringComparison.Ordinal);
        Assert.Contains("New-HubRelease.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("New-HubUserSetup.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("New-HubMacPackage.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("New-HubLinuxPackages.ps1", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("wix --version", workflow, StringComparison.Ordinal);
        Assert.Contains("secrets.HUB_UPDATE_PRIVATE_KEY", workflow, StringComparison.Ordinal);
        Assert.Contains("hdiutil attach", workflow, StringComparison.Ordinal);
        Assert.Contains("github.com/goreleaser/nfpm/v2/cmd/nfpm@v2.47.0", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain(".msi", packager, StringComparison.Ordinal);
        Assert.Contains("Lakona.Hub.Setup.exe", packager, StringComparison.Ordinal);
        Assert.Contains(".dmg", packager, StringComparison.Ordinal);
        Assert.Contains("linux-x64.deb", packager, StringComparison.Ordinal);
        Assert.Contains("linux-x64.rpm", packager, StringComparison.Ordinal);
        Assert.Contains("lakona-hub-manifest.json", packager, StringComparison.Ordinal);
        Assert.Contains("<PublishAot Condition=", project, StringComparison.Ordinal);
        Assert.Contains("'$(Configuration)' == 'Release' and '$(DesignTimeBuild)' != 'true'", project, StringComparison.Ordinal);
        Assert.Contains("<IsAotCompatible>true</IsAotCompatible>", project, StringComparison.Ordinal);
        Assert.Contains("<ILLinkTreatWarningsAsErrors>true</ILLinkTreatWarningsAsErrors>", project, StringComparison.Ordinal);
        Assert.Contains("<ApplicationIcon>Assets\\lakona-hub.ico</ApplicationIcon>", project, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(root, "scripts", "hub", "New-HubWindowsPackage.ps1")));
        Assert.True(File.Exists(Path.Combine(root, "src", "Lakona.Hub", "Assets", "lakona-hub.ico")));
        Assert.True(File.Exists(Path.Combine(root, "src", "Lakona.Hub", "Assets", "lakona-hub-2048.png")));
        Assert.Contains("CFBundleIconFile", File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubMacPackage.ps1")), StringComparison.Ordinal);
        Assert.Contains("iconutil -c icns", File.ReadAllText(Path.Combine(root, "scripts", "hub", "New-HubMacPackage.ps1")), StringComparison.Ordinal);
        Assert.Contains("$maxCreateAttempts = 3", macPackager, StringComparison.Ordinal);
        Assert.Contains("Resource busy", macPackager, StringComparison.Ordinal);
        Assert.Contains("Start-Sleep", macPackager, StringComparison.Ordinal);
        Assert.Contains(
            "if (-not $isResourceBusy -or $attempt -eq $maxCreateAttempts)",
            macPackager,
            StringComparison.Ordinal);
        Assert.Contains("Icon=dev.lakona.hub", linuxDesktopEntry, StringComparison.Ordinal);
        Assert.Contains("StartupWMClass=Lakona.Hub", linuxDesktopEntry, StringComparison.Ordinal);
        Assert.Contains("/usr/share/pixmaps/dev.lakona.hub.png", linuxPackageConfig, StringComparison.Ordinal);
        Assert.Contains("postinstall: scripts/hub/linux/update-desktop-caches.sh", linuxPackageConfig, StringComparison.Ordinal);
        Assert.Contains("postremove: scripts/hub/linux/update-desktop-caches.sh", linuxPackageConfig, StringComparison.Ordinal);
        Assert.Contains("update-desktop-database", linuxCacheUpdater, StringComparison.Ordinal);
        Assert.Contains("gtk-update-icon-cache", linuxCacheUpdater, StringComparison.Ordinal);
    }

    [Fact]
    public void Workflow_IsReusableAndPublishesTheCallingMainCommitFromTheProjectVersion()
    {
        var root = FindRepositoryRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-hub.yml"));

        Assert.Contains("workflow_call:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("  push:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.Contains("Lakona Hub releases must be published from main", workflow, StringComparison.Ordinal);
        Assert.Contains("fetch-depth: 0", workflow, StringComparison.Ordinal);
        Assert.Contains("$version = & ./scripts/hub/Get-HubReleaseVersion.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("Reject an already-published version", workflow, StringComparison.Ordinal);
        Assert.Contains("Bump src/Lakona.Hub/Lakona.Hub.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("Invoke-TestSuite.ps1 -Project tests/Lakona.Hub.Tests/Lakona.Hub.Tests.csproj", workflow, StringComparison.Ordinal);
        Assert.Contains("-Suite HubVersion -Configuration Release", workflow, StringComparison.Ordinal);
        Assert.Contains("-Suite WindowsInstaller -Configuration Release", workflow, StringComparison.Ordinal);
        Assert.Contains("-p:Version=${{ needs.validate.outputs.version }}", workflow, StringComparison.Ordinal);
        Assert.Contains("--target '${{ github.sha }}'", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.version", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("github.ref_name", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release upload", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_pipeline_publishes_hub_only_after_nuget_succeeds()
    {
        var root = FindRepositoryRoot();
        var pipeline = File.ReadAllText(Path.Combine(root, ".github", "workflows", "publish-nuget.yml"));

        Assert.Contains("publish-nuget:", pipeline, StringComparison.Ordinal);
        Assert.Contains("environment: release", pipeline, StringComparison.Ordinal);
        var validate = pipeline.IndexOf("./scripts/hub/Get-HubReleaseVersion.ps1", StringComparison.Ordinal);
        var stage = pipeline.IndexOf("./scripts/nuget/New-ReleaseFeed.ps1", StringComparison.Ordinal);
        var smoke = pipeline.IndexOf("./scripts/nuget/Test-ReleaseFeed.ps1", StringComparison.Ordinal);
        var verify = pipeline.IndexOf("./scripts/nuget/Publish-ReleaseFeed.ps1 -VerifyOnly", StringComparison.Ordinal);
        var login = pipeline.IndexOf("uses: NuGet/login", StringComparison.Ordinal);
        var publish = pipeline.LastIndexOf("./scripts/nuget/Publish-ReleaseFeed.ps1", StringComparison.Ordinal);
        Assert.True(validate >= 0 && validate < stage && stage < smoke);
        Assert.True(smoke < verify && verify < login && login < publish);
        Assert.Contains("candidate_manifest: ${{ steps.candidates.outputs.manifest }}", pipeline, StringComparison.Ordinal);
        Assert.Equal(2, pipeline.Split("-ManifestHash '${{ needs.tests.outputs.candidate_manifest }}'").Length - 1);
        Assert.Contains("publish-hub:", pipeline, StringComparison.Ordinal);
        Assert.Contains("needs: [tests, publish-nuget]", pipeline, StringComparison.Ordinal);
        Assert.Contains("needs.publish-nuget.result == 'success'", pipeline, StringComparison.Ordinal);
        Assert.Contains("uses: ./.github/workflows/publish-hub.yml", pipeline, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(root, ".github", "workflows", "tests-linux.yml")));
    }

    [Fact]
    public void LinuxPackageConfig_ReferencesExistingRepositoryFiles()
    {
        var root = FindRepositoryRoot();
        var configPath = Path.Combine(root, "scripts", "hub", "linux", "nfpm.yaml");
        var configLines = File.ReadAllLines(configPath);

        var repositorySources = configLines
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("- src: ", StringComparison.Ordinal))
            .Select(line => line[7..].Trim())
            .Where(source => !source.Contains("${", StringComparison.Ordinal))
            .Where(source => !Path.IsPathRooted(source));

        foreach (var source in repositorySources)
        {
            Assert.True(
                File.Exists(Path.Combine(root, source)),
                $"The Linux package source does not exist: {source}");
        }
    }

    [Fact]
    public async Task Packager_CreatesInstallerManifestForEveryPlatform()
    {
        var root = FindRepositoryRoot();
        var temporary = Path.Combine(Path.GetTempPath(), $"lakona-hub-packager-{Guid.NewGuid():N}");
        var publish = Path.Combine(temporary, "publish");
        var output = Path.Combine(temporary, "output");
        try
        {
            WriteInstallerPackages(publish, "1.1.0");
            await RunPackagerAsync(root, publish, output, "1.1.0");

            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(
                Path.Combine(output, "lakona-hub-manifest.json"),
                TestContext.Current.CancellationToken));
            var platforms = manifest.RootElement.GetProperty("platforms");
            Assert.Equal(6, platforms.EnumerateObject().Count());
            Assert.EndsWith("-user.zip", platforms.GetProperty("win-x64-user").GetProperty("full").GetProperty("assetName").GetString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(output, "Lakona.Hub.Setup.exe")));
            Assert.False(platforms.TryGetProperty("win-x64", out _));
            Assert.Empty(Directory.GetFiles(output, "*.msi"));
            foreach (var platform in platforms.EnumerateObject())
            {
                var full = platform.Value.GetProperty("full");
                var package = await File.ReadAllBytesAsync(
                    Path.Combine(output, full.GetProperty("assetName").GetString()!),
                    TestContext.Current.CancellationToken);
                Assert.Equal(package.LongLength, full.GetProperty("size").GetInt64());
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(package)), full.GetProperty("sha256").GetString());
                Assert.Empty(platform.Value.GetProperty("deltas").EnumerateArray());
            }
            Assert.EndsWith(".dmg", platforms.GetProperty("osx-x64").GetProperty("full").GetProperty("assetName").GetString(), StringComparison.Ordinal);
            Assert.EndsWith(".dmg", platforms.GetProperty("osx-arm64").GetProperty("full").GetProperty("assetName").GetString(), StringComparison.Ordinal);
            Assert.Contains("linux", platforms.GetProperty("linux-x64-deb").GetProperty("full").GetProperty("assetName").GetString(), StringComparison.Ordinal);
            Assert.Contains("linux", platforms.GetProperty("linux-x64-rpm").GetProperty("full").GetProperty("assetName").GetString(), StringComparison.Ordinal);
            Assert.Equal("lakona-hub-1.1.0-linux-x64.pkg.tar.zst", platforms.GetProperty("linux-x64-arch").GetProperty("full").GetProperty("assetName").GetString());
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                Directory.Delete(temporary, recursive: true);
            }
        }
    }

    private static void WriteInstallerPackages(string publish, string version)
    {
        var files = new Dictionary<string, string>
        {
            ["hub-win-x64-package"] = $"lakona-hub-{version}-win-x64-user.zip",
            ["hub-osx-x64-package"] = $"lakona-hub-{version}-osx-x64.dmg",
            ["hub-osx-arm64-package"] = $"lakona-hub-{version}-osx-arm64.dmg"
        };
        foreach (var (directory, file) in files)
        {
            var root = Path.Combine(publish, directory);
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, file), directory);
        }

        File.WriteAllText(Path.Combine(publish, "hub-win-x64-package", "Lakona.Hub.Setup.exe"), "offline setup");
        var linux = Path.Combine(publish, "hub-linux-packages");
        Directory.CreateDirectory(linux);
        File.WriteAllText(Path.Combine(linux, $"lakona-hub-{version}-linux-x64.deb"), $"deb-{version}");
        File.WriteAllText(Path.Combine(linux, $"lakona-hub-{version}-linux-x64.rpm"), $"rpm-{version}");
        File.WriteAllText(Path.Combine(linux, $"lakona-hub-{version}-linux-x64.pkg.tar.zst"), $"arch-{version}");
    }

    private static async Task RunPackagerAsync(
        string root,
        string publish,
        string output,
        string version)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = root
        };
        foreach (var argument in new[]
        {
            "-NoProfile", "-File", Path.Combine(root, "scripts", "hub", "New-HubRelease.ps1"),
            "-Version", version,
            "-Tag", $"hub-v{version}",
            "-Repository", "bruce48x/Lakona",
            "-PublishRoot", publish,
            "-OutputRoot", output
        })
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start PowerShell.");
        var outputText = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errorText = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"Packager failed. Output: {outputText}{Environment.NewLine}Error: {errorText}");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Lakona.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
