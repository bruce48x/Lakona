using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lakona.Hub.Updates;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class HubUpdateServiceTests
{
    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact]
    public async Task UnsupportedLinuxRuntimeReportsUpdateFailureWithoutPreventingStartup()
    {
        using var client = new HttpClient(new StubHandler(new Dictionary<string, string>()));
        var detectionCount = 0;
        var service = new HubUpdateService(client, "1.2.0", () =>
        {
            detectionCount++;
            return "linux-x64-" + LinuxPackageFormat.Detect("ID=org.freedesktop.Platform", _ => false);
        }, Path.GetTempPath());
        using var workflow = new HubUpdateWorkflow(service, new HubLocalization(HubLanguage.English));

        Assert.Equal(0, detectionCount);
        await workflow.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, detectionCount);
        Assert.Contains("Debian, RPM, or Arch Linux", workflow.StatusText, StringComparison.Ordinal);
        Assert.True(workflow.CanExecute);
        Assert.Null(workflow.Capture());

        var outcome = await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HubUpdateActionOutcome.Failed, outcome);
        Assert.Equal(2, detectionCount);
        Assert.True(workflow.CanExecute);
        Assert.Null(workflow.Capture());
    }

    [Fact]
    public async Task CheckAsync_UsesWindowsInstallerInsteadOfPortableDelta()
    {
        using var fixture = new UpdateFeedFixture("1.2.0", "win-x64", "1.3.0", deltaFrom: "1.2.0");
        var service = fixture.CreateService();

        var update = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(update);
        Assert.Equal("1.3.0", update.Version);
        Assert.Equal("hub-full.msi", update.Asset.AssetName);
    }

    [Theory]
    [InlineData("linux-x64-deb", "hub-full.deb")]
    [InlineData("linux-x64-arch", "hub-full.pkg.tar.zst")]
    public async Task CheckAsync_FallsBackToFullPackageWithoutMatchingDelta(string platform, string assetName)
    {
        using var fixture = new UpdateFeedFixture("1.1.0", platform, "1.3.0", deltaFrom: "1.1.0");
        var service = fixture.CreateService();

        var update = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(update);
        Assert.Equal(assetName, update.Asset.AssetName);
    }

    [Theory]
    [InlineData("ID=ubuntu\nID_LIKE=debian", "deb")]
    [InlineData("ID=rocky\nID_LIKE=\"rhel centos fedora\"", "rpm")]
    [InlineData("ID=opensuse-tumbleweed\nID_LIKE=\"opensuse suse\"", "rpm")]
    [InlineData("ID=arch", "arch")]
    [InlineData("ID=omarchy\nID_LIKE=arch", "arch")]
    public void LinuxPackageFormat_DetectsDistributionFamily(string osRelease, string expected)
    {
        Assert.Equal(expected, LinuxPackageFormat.Detect(osRelease, _ => false));
    }

    [Theory]
    [InlineData("/usr/bin/dpkg", "deb")]
    [InlineData("/usr/bin/pacman", "arch")]
    public void LinuxPackageFormat_FallsBackToInstalledPackageManager(string packageManager, string expected)
    {
        Assert.Equal(expected, LinuxPackageFormat.Detect("ID=unknown", path => path == packageManager));
    }

    [Theory]
    [InlineData("ID=fedora", "rpm")]
    [InlineData("ID=ubuntu\nID_LIKE=debian", "deb")]
    [InlineData("ID=omarchy\nID_LIKE=arch", "arch")]
    public void LinuxPackageFormat_FlatpakUsesHostInsteadOfRuntime(string hostRelease, string expected)
    {
        var files = new Dictionary<string, string>
        {
            ["/.flatpak-info"] = "",
            ["/etc/os-release"] = "ID=org.freedesktop.platform",
            ["/run/host/os-release"] = hostRelease
        };

        Assert.Equal(expected, LinuxPackageFormat.Current(files.ContainsKey, path => files[path]));
    }

    [Fact]
    public void LinuxPackageFormat_MissingHostMetadataDoesNotUseSandboxPackageManager()
    {
        var files = new Dictionary<string, string>
        {
            ["/.flatpak-info"] = "",
            ["/etc/os-release"] = "ID=ubuntu",
            ["/usr/bin/dpkg"] = ""
        };

        Assert.Throws<PlatformNotSupportedException>(() =>
            LinuxPackageFormat.Current(files.ContainsKey, path => files[path]));
        files["/run/host/usr/bin/rpm"] = "";
        Assert.Equal("rpm", LinuxPackageFormat.Current(files.ContainsKey, path => files[path]));
    }

    [Fact]
    public void LinuxPackageFormat_NativeUsesLocalReleaseEvenIfHostMetadataExists()
    {
        var files = new Dictionary<string, string>
        {
            ["/etc/os-release"] = "ID=ubuntu",
            ["/run/host/os-release"] = "ID=fedora"
        };

        Assert.Equal("deb", LinuxPackageFormat.Current(files.ContainsKey, path => files[path]));
    }

    [Theory]
    [InlineData("linux-x64-deb", "lakona-hub-2.0.0-linux-x64.deb")]
    [InlineData("linux-x64-arch", "lakona-hub-2.0.0-linux-x64.pkg.tar.zst")]
    public async Task PrepareAndLaunchAsync_OpensVerifiedSystemPackageWithoutReplacingInstallation(string platform, string assetName)
    {
        var package = Encoding.UTF8.GetBytes("native package");
        const string tag = "hub-v2.0.0";
        var asset = new HubReleaseAsset(
            assetName,
            Convert.ToHexStringLower(SHA256.HashData(package)),
            package.Length);
        var url = $"https://github.com/bruce48x/Lakona/releases/download/{tag}/{assetName}";
        var root = Path.Combine(Path.GetTempPath(), $"lakona-hub-native-update-{Guid.NewGuid():N}");
        var launcher = new RecordingPackageLauncher();
        using var client = new HttpClient(new ByteArrayHandler(url, package));
        try
        {
            var service = new HubUpdateService(client, "1.0.0", platform, root, launcher);
            var update = new HubAvailableUpdate("2.0.0", platform, tag, asset);
            var progress = new RecordingProgress<HubUpdateProgress>();

            var result = await service.PrepareAndLaunchAsync(
                update,
                progress,
                TestContext.Current.CancellationToken);

            Assert.Equal(HubUpdateLaunchResult.ApplicationRestartInitiated, result);
            Assert.NotNull(launcher.PackagePath);
            Assert.Equal(assetName, Path.GetFileName(launcher.PackagePath));
            Assert.Equal(package, await File.ReadAllBytesAsync(launcher.PackagePath, TestContext.Current.CancellationToken));
            Assert.Contains(progress.Values, value =>
                value.Stage == HubUpdateStage.Downloading && value.BytesReceived == 0 && value.TotalBytes == package.Length);
            Assert.Contains(progress.Values, value =>
                value.Stage == HubUpdateStage.Downloading && value.BytesReceived == package.Length && value.Percentage == 100);
            Assert.Equal(HubUpdateStage.Installing, progress.Values[^1].Stage);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("win-x64-user", "1.0.0", false)]
    [InlineData("osx-arm64", "1.0.0", false)]
    [InlineData("win-x64", "2.0.0", false)]
    [InlineData("win-x64", "2.1.0", false)]
    [InlineData("win-x64", "1.0.0", true)]
    public async Task Download_and_handoff_both_require_a_compatible_installation(
        string platform, string version, bool migrateBeforeLaunch)
    {
        const string tag = "hub-v2.0.0";
        const string name = "Lakona.Hub.msi";
        var bytes = Encoding.UTF8.GetBytes("test package");
        var candidate = new HubAvailableUpdate("2.0.0", "win-x64", tag,
            new HubReleaseAsset(name, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length));
        var handler = new ByteArrayHandler($"https://github.com/bruce48x/Lakona/releases/download/{tag}/{name}", bytes);
        using var client = new HttpClient(handler);
        var root = Directory.CreateTempSubdirectory("lakona-hub-update-target-");
        try
        {
            var launcher = new RecordingPackageLauncher();
            var service = new HubUpdateService(client, version, () => platform, root.FullName, launcher);
            var progress = new MigrationProgress(() => { if (migrateBeforeLaunch) platform = "win-x64-user"; });

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.PrepareAndLaunchAsync(candidate, progress, TestContext.Current.CancellationToken));

            Assert.Equal(migrateBeforeLaunch ? 1 : 0, handler.RequestCount);
            Assert.Null(launcher.PackagePath);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class MigrationProgress(Action migrate) : IProgress<HubUpdateProgress>
    {
        public void Report(HubUpdateProgress value)
        {
            if (value.Stage == HubUpdateStage.LaunchingInstaller) migrate();
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task PrepareAndLaunchAsync_ReusesOnlyVerifiedCachedPackage(bool corruptCache, int expectedDownloads)
    {
        const string platform = "linux-x64-arch";
        const string filename = "lakona-hub-2.0.0-linux-x64.pkg.tar.zst";
        const string tag = "hub-v2.0.0";
        var package = Encoding.UTF8.GetBytes("verified package");
        var update = new HubAvailableUpdate("2.0.0", platform, tag,
            new HubReleaseAsset(filename, Convert.ToHexStringLower(SHA256.HashData(package)), package.Length));
        var handler = new ByteArrayHandler($"https://github.com/bruce48x/Lakona/releases/download/{tag}/{filename}", package);
        using var client = new HttpClient(handler);
        var root = Directory.CreateTempSubdirectory("lakona-hub-cached-update-");
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            var directory = root.CreateSubdirectory(Path.Combine(update.Version, update.Platform));
            var path = Path.Combine(directory.FullName, filename);
            var cached = (byte[])package.Clone();
            if (corruptCache)
            {
                cached[0] ^= 1;
            }
            await File.WriteAllBytesAsync(path, cached, cancellationToken);
            var launcher = new RecordingPackageLauncher();
            var service = new HubUpdateService(client, "1.0.0", platform, root.FullName, launcher);

            await service.PrepareAndLaunchAsync(update, cancellationToken: cancellationToken);

            Assert.Equal(expectedDownloads, handler.RequestCount);
            Assert.Equal(path, launcher.PackagePath);
            Assert.Equal(package, await File.ReadAllBytesAsync(path, cancellationToken));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory(Skip = "Requires a Linux shell process.", SkipUnless = nameof(IsLinux))]
    [InlineData(1, "failed to init transaction (unable to lock database)")]
    [InlineData(126, "System authorization was canceled.")]
    public async Task LinuxPackageInstaller_ReportsTheReasonInstallationFailed(int exitCode, string expected)
    {
        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("printf '%s\\n' 'error: failed to init transaction (unable to lock database)' >&2; exit \"$1\"");
        startInfo.ArgumentList.Add("installer");
        startInfo.ArgumentList.Add(exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LinuxPackageInstaller.InstallAsync(startInfo, TestContext.Current.CancellationToken));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deb", "/usr/bin/apt-get", "install", "--yes")]
    [InlineData("pkg.tar.zst", "/usr/bin/pacman", "-U", "--noconfirm")]
    public void LinuxPackageInstaller_UsesNativePackageManagerThroughPolicyKit(
        string extension, string manager, string operation, string confirmation)
    {
        var packagePath = Path.Combine(Path.GetTempPath(), "lakona hub." + extension);
        var existingPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/usr/bin/pkexec",
            manager
        };

        var startInfo = LinuxPackageInstaller.CreateStartInfo(packagePath, existingPaths.Contains);

        Assert.Equal("/usr/bin/pkexec", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(
            [manager, operation, confirmation, Path.GetFullPath(packagePath)],
            startInfo.ArgumentList);
    }

    [Fact]
    public void LinuxPackageInstaller_UsesAvailableRpmPackageManager()
    {
        var packagePath = Path.Combine(Path.GetTempPath(), "lakona-hub.rpm");
        var existingPaths = new HashSet<string>(StringComparer.Ordinal)
        {
            "/usr/bin/pkexec",
            "/usr/bin/dnf"
        };

        var startInfo = LinuxPackageInstaller.CreateStartInfo(packagePath, existingPaths.Contains);

        Assert.Equal(
            ["/usr/bin/dnf", "install", "--assumeyes", Path.GetFullPath(packagePath)],
            startInfo.ArgumentList);
    }

    [Fact]
    public void LinuxPackageInstaller_RejectsMissingPolicyKit()
    {
        var exception = Assert.Throws<PlatformNotSupportedException>(() =>
            LinuxPackageInstaller.CreateStartInfo("/tmp/lakona-hub.deb", _ => false));

        Assert.Contains("PolicyKit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxPackageInstaller_StartsInstalledHubAsDesktopApplication()
    {
        var startInfo = LinuxPackageInstaller.CreateInstalledHubStartInfo();

        Assert.Equal("/usr/bin/lakona-hub", startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            startInfo.WorkingDirectory);
    }

    [Theory]
    [InlineData("rpm", "/usr/bin/dnf5", "install", "--assumeyes")]
    [InlineData("deb", "/usr/bin/apt-get", "install", "--yes")]
    [InlineData("pkg.tar.zst", "/usr/bin/pacman", "-U", "--noconfirm")]
    public void LinuxPackageInstaller_FlatpakRunsHostPolicyKitAndPackageManager(
        string extension, string manager, string operation, string confirmation)
    {
        var packagePath = Path.Combine(Path.GetTempPath(), "lakona hub." + extension);
        var paths = new HashSet<string>
        {
            "/usr/bin/flatpak-spawn", "/run/host/usr/bin/pkexec", "/run/host" + manager
        };
        var startInfo = LinuxPackageInstaller.CreateStartInfo(packagePath, paths.Contains, isFlatpak: true);

        Assert.Equal("/usr/bin/flatpak-spawn", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(new[] { "--host", "--directory=" + Path.GetDirectoryName(packagePath),
            "/usr/bin/pkexec", manager, operation, confirmation, packagePath }, startInfo.ArgumentList);
    }

    [Fact]
    public void LinuxPackageInstaller_FlatpakRequiresBridgeAndHostPolicyKit()
    {
        var missingBridge = Assert.Throws<PlatformNotSupportedException>(() =>
            LinuxPackageInstaller.CreateStartInfo("/tmp/hub.rpm", _ => false, isFlatpak: true));
        Assert.Contains("flatpak-spawn", missingBridge.Message, StringComparison.Ordinal);
        var missingHostPolicyKit = Assert.Throws<PlatformNotSupportedException>(() =>
            LinuxPackageInstaller.CreateStartInfo("/tmp/hub.rpm",
                path => path is "/usr/bin/flatpak-spawn" or "/usr/bin/pkexec" or "/usr/bin/dnf5", isFlatpak: true));
        Assert.Contains("PolicyKit", missingHostPolicyKit.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LinuxPackageInstaller_FlatpakRestartsOnHostWithoutTyingLifetimeToBridge()
    {
        var startInfo = LinuxPackageInstaller.CreateInstalledHubStartInfo(isFlatpak: true);

        Assert.Equal("/usr/bin/flatpak-spawn", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.Equal(new[] { "--host", "--directory=" + startInfo.WorkingDirectory, "/usr/bin/lakona-hub" }, startInfo.ArgumentList);
    }

    [Fact]
    public void WindowsUpdateHandoff_CopiesWorkerAndStartsIt()
    {
        var processFactory = new RecordingUpdateProcessFactory();
        var copies = new List<(string Source, string Destination)>();
        var executablePath = Path.GetFullPath(Path.Combine("installed", "Lakona.Hub.exe"));
        var packagePath = Path.GetFullPath(Path.Combine("updates", "lakona-hub-2.0.0-win-x64.msi"));
        var handoff = new WindowsUpdateHandoff(
            processFactory,
            42,
            executablePath,
            (source, destination) => copies.Add((source, destination)));

        handoff.Start(packagePath);

        var copy = Assert.Single(copies);
        Assert.Equal(executablePath, copy.Source);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(packagePath)!, "Lakona.Hub.UpdateWorker.exe"), copy.Destination);
        var startInfo = Assert.Single(processFactory.StartInfos);
        Assert.Equal(copy.Destination, startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal(
            [WindowsUpdateWorker.Command, "42", packagePath, executablePath],
            startInfo.ArgumentList);
    }

    [Fact]
    public async Task WindowsPackageLauncher_RestartsUpdatedApplication()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var processFactory = new RecordingUpdateProcessFactory();
        var executablePath = Path.GetFullPath(Path.Combine("installed", "Lakona.Hub.exe"));
        var packagePath = Path.GetFullPath(Path.Combine("updates", "lakona-hub-2.0.0-win-x64.msi"));
        var handoff = new WindowsUpdateHandoff(
            processFactory,
            42,
            executablePath,
            (_, _) => { });
        var launcher = new HubSystemPackageLauncher(handoff);

        var result = await launcher.OpenAsync(packagePath, TestContext.Current.CancellationToken);

        Assert.Equal(HubUpdateLaunchResult.ApplicationRestartInitiated, result);
        Assert.Single(processFactory.StartInfos);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3010)]
    public async Task WindowsUpdateWorker_WaitsForHubInstallsMsiAndRestartsApplication(int installerExitCode)
    {
        var processFactory = new RecordingUpdateProcessFactory(installerExitCode);
        var packagePath = Path.GetFullPath(Path.Combine("updates", "lakona hub.msi"));
        var executablePath = Path.GetFullPath(Path.Combine("installed", "Lakona.Hub.exe"));
        var request = new WindowsUpdateWorkerRequest(42, packagePath, executablePath);

        var exitCode = await WindowsUpdateWorker.RunAsync(
            request,
            processFactory,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal([42], processFactory.WaitedProcessIds);
        Assert.Equal(2, processFactory.StartInfos.Count);
        var installer = processFactory.StartInfos[0];
        Assert.Equal("msiexec.exe", installer.FileName);
        Assert.True(installer.UseShellExecute);
        Assert.Equal("runas", installer.Verb);
        Assert.Equal(
            ["/i", packagePath, "/passive", "/norestart", "/log", packagePath + ".install.log"],
            installer.ArgumentList);
        Assert.Equal(executablePath, processFactory.StartInfos[1].FileName);
    }

    [Fact]
    public async Task WindowsUpdateWorker_RestartsExistingApplicationWhenInstallationFails()
    {
        var processFactory = new RecordingUpdateProcessFactory(installerExitCode: 1602);
        var request = new WindowsUpdateWorkerRequest(
            42,
            Path.GetFullPath(Path.Combine("updates", "lakona-hub.msi")),
            Path.GetFullPath(Path.Combine("installed", "Lakona.Hub.exe")));

        var exitCode = await WindowsUpdateWorker.RunAsync(
            request,
            processFactory,
            TestContext.Current.CancellationToken);

        Assert.Equal(1602, exitCode);
        Assert.Equal(2, processFactory.StartInfos.Count);
        Assert.Equal(request.InstalledApplicationPath, processFactory.StartInfos[1].FileName);
    }

    [Fact]
    public void WindowsUpdateWorker_ParsesHandoffArguments()
    {
        var packagePath = Path.GetFullPath(Path.Combine("updates", "lakona-hub.msi"));
        var executablePath = Path.GetFullPath(Path.Combine("installed", "Lakona.Hub.exe"));

        var parsed = WindowsUpdateWorker.TryParse(
            [WindowsUpdateWorker.Command, "42", packagePath, executablePath],
            out var request);

        Assert.True(parsed);
        Assert.Equal(new WindowsUpdateWorkerRequest(42, packagePath, executablePath), request);
    }

    [Fact]
    public async Task CheckAsync_ReturnsNullWhenInstalledVersionIsCurrent()
    {
        using var fixture = new UpdateFeedFixture("1.3.0", "osx-arm64", "1.3.0", deltaFrom: "1.2.0");

        var update = await fixture.CreateService().CheckAsync(TestContext.Current.CancellationToken);

        Assert.Null(update);
    }

    [Fact]
    public async Task CheckAsync_SelectsHighestVersionWhenGitHubReleasesAreNotVersionOrdered()
    {
        const string olderManifestUrl = "https://downloads.example/lakona-hub-manifest-0.2.8.json";
        const string newerManifestUrl = "https://downloads.example/lakona-hub-manifest-0.2.12.json";
        var releases = $$"""
            [{
              "draft": false,
              "prerelease": false,
              "tag_name": "hub-v0.2.8",
              "assets": [{
                "name": "lakona-hub-manifest.json",
                "browser_download_url": "{{olderManifestUrl}}"
              }]
            }, {
              "draft": false,
              "prerelease": false,
              "tag_name": "hub-v0.2.12",
              "assets": [{
                "name": "lakona-hub-manifest.json",
                "browser_download_url": "{{newerManifestUrl}}"
              }]
            }]
            """;
        using var client = new HttpClient(new StubHandler(new Dictionary<string, string>
        {
            [Feed] = releases,
            [olderManifestUrl] = SerializeManifest("0.2.8", "win-x64"),
            [newerManifestUrl] = SerializeManifest("0.2.12", "win-x64")
        }));
        var service = new HubUpdateService(client, "0.2.8", "win-x64", Path.GetTempPath());

        var update = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(update);
        Assert.Equal("0.2.12", update.Version);
    }

    private const string Feed = "https://api.github.com/repos/bruce48x/Lakona/releases?per_page=100";
    private const string SecondPage = Feed + "&page=2";

    private static string Release(string version) => $$"""
        {"draft":false,"prerelease":false,"tag_name":"hub-v{{version}}",
         "assets":[{"name":"lakona-hub-manifest.json","browser_download_url":"https://downloads.example/{{version}}"}]}
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckAsync_OnlyReadsTheSelectedStableManifest(bool reverse)
    {
        var entries = new[] { "1.2.0", "1.3.0", "0.9.0", "1.0.0", "2.0.0-preview.1" }.Select(Release);
        var handler = new StubHandler(new Dictionary<string, string>
        {
            [Feed] = $"[{string.Join(",", reverse ? entries.Reverse() : entries)}]",
            ["https://downloads.example/1.3.0"] = SerializeManifest("1.3.0", "win-x64-user"),
            ["https://downloads.example/1.2.0"] = SerializeManifest("1.2.0", "osx-arm64"),
            ["https://downloads.example/0.9.0"] = """{"schemaVersion":999}"""
        });
        using var client = new HttpClient(handler);
        var service = new HubUpdateService(client, "1.0.0", "win-x64-user", Path.GetTempPath());

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal("1.3.0", result?.Version);
        Assert.Equal([Feed, "https://downloads.example/1.3.0"], handler.Requests);
    }

    [Fact]
    public async Task CheckAsync_ConsidersTheNextPageBeforeRequestingAnyManifest()
    {
        var handler = new StubHandler(new Dictionary<string, string>
        {
            [Feed] = $"[{Release("1.2.0")}]",
            [SecondPage] = $"[{Release("1.10.0")}]",
            ["https://downloads.example/1.10.0"] = SerializeManifest("1.10.0", "win-x64-user")
        });
        using var client = new HttpClient(handler);
        var service = new HubUpdateService(client, "1.0.0", "win-x64-user", Path.GetTempPath());

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal("1.10.0", result?.Version);
        Assert.Equal([Feed, SecondPage, "https://downloads.example/1.10.0"], handler.Requests);
    }

    [Fact]
    public async Task CheckAsync_DoesNotRequestManifestsWhenNoStableUpgradeExists()
    {
        var draft = Release("1.4.0").Replace("\"draft\":false", "\"draft\":true");
        var prerelease = Release("1.5.0").Replace("\"prerelease\":false", "\"prerelease\":true");
        var handler = new StubHandler(new Dictionary<string, string>
        {
            [Feed] = $"[{Release("0.9.0")},{Release("1.2.0")},{Release("1.3.0-preview")},{draft},{prerelease}]"
        });
        using var client = new HttpClient(handler);
        var service = new HubUpdateService(client, "1.2.0", "win-x64-user", Path.GetTempPath());

        Assert.Null(await service.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal([Feed], handler.Requests);
    }

    [Theory]
    [InlineData(Feed)]
    [InlineData("https://other.example/releases?page=2")]
    public async Task CheckAsync_RejectsAnInvalidPageLinkBeforeFetchingTheManifest(string next)
    {
        var handler = new StubHandler(new Dictionary<string, string> { [Feed] = $"[{Release("1.3.0")}]" }, next);
        using var client = new HttpClient(handler);
        var service = new HubUpdateService(client, "1.0.0", "win-x64-user", Path.GetTempPath());

        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync(TestContext.Current.CancellationToken));
        Assert.Equal([Feed], handler.Requests);
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("version")]
    [InlineData("schema")]
    [InlineData("missing")]
    public async Task CheckAsync_SurfacesAnUnusableHighestReleaseWithoutDowngrading(string failure)
    {
        var newest = Release("1.3.0");
        if (failure == "missing") newest = newest.Replace("lakona-hub-manifest.json", "unrelated.txt");
        var manifest = SerializeManifest("1.3.0", failure == "platform" ? "osx-arm64" : "win-x64-user");
        if (failure == "version")
            manifest = SerializeManifest("1.4.0", "win-x64-user").Replace("hub-v1.4.0", "hub-v1.3.0");
        var handler = new StubHandler(new Dictionary<string, string>
        {
            [Feed] = $"[{Release("1.2.0")},{newest}]",
            ["https://downloads.example/1.2.0"] = SerializeManifest("1.2.0", "win-x64-user"),
            ["https://downloads.example/1.3.0"] = failure == "schema" ? """{"schemaVersion":999}""" : manifest
        });
        using var client = new HttpClient(handler);
        var service = new HubUpdateService(client, "1.0.0", "win-x64-user", Path.GetTempPath());

        if (failure == "platform")
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => service.CheckAsync(TestContext.Current.CancellationToken));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain("https://downloads.example/1.2.0", handler.Requests);
    }

    private static string SerializeManifest(string version, string platform)
    {
        var manifest = new HubReleaseManifest(
            1,
            version,
            $"hub-v{version}",
            DateTimeOffset.UtcNow,
            "bruce48x/Lakona",
            new Dictionary<string, HubReleasePlatform>
            {
                [platform] = new(
                    "lakona-hub",
                    "Lakona.Hub.exe",
                    new HubReleaseAsset("hub-full.msi", new string('a', 64), 100),
                    [])
            });
        return JsonSerializer.Serialize(manifest, HubReleaseManifest.JsonOptions);
    }

    private sealed class UpdateFeedFixture : IDisposable
    {
        private const string ManifestUrl = "https://downloads.example/lakona-hub-manifest.json";
        private readonly string currentVersion;
        private readonly string platform;
        private readonly string updateRoot;
        private readonly HttpClient client;

        public UpdateFeedFixture(string currentVersion, string platform, string releaseVersion, string deltaFrom)
        {
            this.currentVersion = currentVersion;
            this.platform = platform;
            updateRoot = Path.Combine(Path.GetTempPath(), $"lakona-hub-feed-{Guid.NewGuid():N}");
            var manifest = new HubReleaseManifest(
                1,
                releaseVersion,
                $"hub-v{releaseVersion}",
                DateTimeOffset.UtcNow,
                "bruce48x/Lakona",
                new Dictionary<string, HubReleasePlatform>
                {
                    [platform] = new(
                        platform.StartsWith("osx", StringComparison.Ordinal) ? "Lakona Hub.app" : "lakona-hub",
                        platform.StartsWith("win", StringComparison.Ordinal) ? "Lakona.Hub.exe" : "Lakona.Hub",
                        new HubReleaseAsset(
                            FullAssetName(platform),
                            new string('a', 64),
                            100),
                        [new HubReleaseDelta(deltaFrom, "hub.delta.zip", new string('b', 64), 25)])
                });
            var releases = $$"""
                [{
                  "draft": false,
                  "prerelease": false,
                  "tag_name": "hub-v{{releaseVersion}}",
                  "assets": [{
                    "name": "lakona-hub-manifest.json",
                    "browser_download_url": "{{ManifestUrl}}"
                  }]
                }]
                """;
            client = new HttpClient(new StubHandler(new Dictionary<string, string>
            {
                [Feed] = releases,
                [ManifestUrl] = JsonSerializer.Serialize(manifest, HubReleaseManifest.JsonOptions)
            }));
        }

        public HubUpdateService CreateService() => new(client, currentVersion, platform, updateRoot);

        private static string FullAssetName(string platform)
        {
            if (platform.StartsWith("win-", StringComparison.Ordinal))
            {
                return "hub-full.msi";
            }

            if (platform.StartsWith("osx-", StringComparison.Ordinal))
            {
                return "hub-full.dmg";
            }

            if (platform.EndsWith("-arch", StringComparison.Ordinal))
            {
                return "hub-full.pkg.tar.zst";
            }

            return platform.EndsWith("-deb", StringComparison.Ordinal) ? "hub-full.deb" : "hub-full.rpm";
        }

        public void Dispose()
        {
            client.Dispose();
            if (Directory.Exists(updateRoot))
            {
                Directory.Delete(updateRoot, recursive: true);
            }
        }
    }

    private sealed class StubHandler(IReadOnlyDictionary<string, string> responses, string? next = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            Requests.Add(uri);
            if (!responses.TryGetValue(uri, out var content))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
            if (uri == Feed && (next != null || responses.ContainsKey(SecondPage)))
                response.Headers.TryAddWithoutValidation("Link", $"<{next ?? SecondPage}>; rel=\"next\", <{SecondPage}>; rel=\"last\"");
            return Task.FromResult(response);
        }
    }

    private sealed class ByteArrayHandler(string url, byte[] content) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(request.RequestUri?.AbsoluteUri == url
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class RecordingPackageLauncher : IHubSystemPackageLauncher
    {
        public string? PackagePath { get; private set; }

        public Task<HubUpdateLaunchResult> OpenAsync(string packagePath, CancellationToken cancellationToken)
        {
            PackagePath = packagePath;
            return Task.FromResult(HubUpdateLaunchResult.ApplicationRestartInitiated);
        }
    }

    private sealed class RecordingUpdateProcessFactory(int installerExitCode = 0) : IHubUpdateProcessFactory
    {
        public List<ProcessStartInfo> StartInfos { get; } = [];

        public List<int> WaitedProcessIds { get; } = [];

        public IHubUpdateProcess? Start(ProcessStartInfo startInfo)
        {
            StartInfos.Add(startInfo);
            return new StubUpdateProcess(StartInfos.Count == 1 ? installerExitCode : 0);
        }

        public Task WaitForExitAsync(int processId, CancellationToken cancellationToken)
        {
            WaitedProcessIds.Add(processId);
            return Task.CompletedTask;
        }
    }

    private sealed class StubUpdateProcess(int exitCode) : IHubUpdateProcess
    {
        public int ExitCode { get; } = exitCode;

        public Task WaitForExitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];

        public void Report(T value) => Values.Add(value);
    }
}
