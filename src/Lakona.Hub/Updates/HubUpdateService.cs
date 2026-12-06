using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lakona.Hub.Installation;

namespace Lakona.Hub.Updates;

internal interface IHubUpdateService
{
    string CurrentVersion { get; }

    Task<HubAvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default);

    Task<HubUpdateLaunchResult> PrepareAndLaunchAsync(
        HubAvailableUpdate update,
        IProgress<HubUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

internal enum HubUpdateLaunchResult
{
    InstallerOpened,
    ApplicationRestartInitiated
}

internal enum HubUpdateStage
{
    Downloading,
    Verifying,
    LaunchingInstaller,
    Installing
}

internal sealed record HubUpdateProgress(
    HubUpdateStage Stage,
    long BytesReceived,
    long TotalBytes)
{
    public double Percentage => TotalBytes <= 0
        ? 0
        : Math.Clamp(BytesReceived * 100d / TotalBytes, 0, 100);
}

internal sealed record HubAvailableUpdate(
    string Version,
    string Platform,
    string Tag,
    HubReleaseAsset Asset);

internal sealed class HubUpdateService : IHubUpdateService
{
    private const string Repository = "bruce48x/Lakona";
    private const string ManifestAssetName = "lakona-hub-manifest.json";
    private readonly HttpClient httpClient;
    private readonly Func<string> platformProvider;
    private readonly string updateRoot;
    private readonly IHubSystemPackageLauncher systemPackageLauncher;

    public HubUpdateService()
        : this(
            CreateHttpClient(),
            CurrentApplicationVersion(),
            HubPlatform.Current,
            HubInstallation.UpdateRoot(),
            new HubSystemPackageLauncher())
    {
    }

    internal HubUpdateService(
        HttpClient httpClient,
        string currentVersion,
        string platform,
        string updateRoot,
        IHubSystemPackageLauncher? systemPackageLauncher = null)
        : this(httpClient, currentVersion, () => platform, updateRoot, systemPackageLauncher)
    {
    }

    internal HubUpdateService(
        HttpClient httpClient,
        string currentVersion,
        Func<string> platformProvider,
        string updateRoot,
        IHubSystemPackageLauncher? systemPackageLauncher = null)
    {
        this.httpClient = httpClient;
        CurrentVersion = currentVersion;
        this.platformProvider = platformProvider;
        this.updateRoot = updateRoot;
        this.systemPackageLauncher = systemPackageLauncher ?? new HubSystemPackageLauncher();
    }

    public string CurrentVersion { get; }

    public async Task<HubAvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var platform = platformProvider();
        using var releasesResponse = await httpClient.GetAsync(
            $"https://api.github.com/repos/{Repository}/releases?per_page=30",
            cancellationToken);
        releasesResponse.EnsureSuccessStatusCode();
        await using var releaseStream = await releasesResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var releases = await JsonDocument.ParseAsync(releaseStream, cancellationToken: cancellationToken);
        HubAvailableUpdate? latestUpdate = null;

        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() ||
                release.GetProperty("prerelease").GetBoolean())
            {
                continue;
            }

            var tag = release.GetProperty("tag_name").GetString();
            if (tag is null || !tag.StartsWith("hub-v", StringComparison.Ordinal))
            {
                continue;
            }

            string? manifestUrl = null;
            foreach (var assetElement in release.GetProperty("assets").EnumerateArray())
            {
                if (string.Equals(assetElement.GetProperty("name").GetString(), ManifestAssetName, StringComparison.Ordinal))
                {
                    manifestUrl = assetElement.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
            if (manifestUrl is null)
            {
                continue;
            }

            var manifestJson = await httpClient.GetStringAsync(manifestUrl, cancellationToken);
            var manifest = HubReleaseManifest.Parse(manifestJson);
            if (!string.Equals(manifest.Tag, tag, StringComparison.Ordinal) ||
                !string.Equals(manifest.Repository, Repository, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The update manifest does not match its GitHub Release.");
            }

            if (HubVersionComparer.Compare(manifest.Version, CurrentVersion) <= 0)
            {
                continue;
            }

            if (latestUpdate is not null &&
                HubVersionComparer.Compare(manifest.Version, latestUpdate.Version) <= 0)
            {
                continue;
            }

            if (!manifest.Platforms.TryGetValue(platform, out var releasePlatform))
            {
                throw new PlatformNotSupportedException($"Release {manifest.Version} does not support {platform}.");
            }

            latestUpdate = new HubAvailableUpdate(
                manifest.Version,
                platform,
                manifest.Tag,
                releasePlatform.Full);
        }

        return latestUpdate;
    }

    public async Task<HubUpdateLaunchResult> PrepareAndLaunchAsync(
        HubAvailableUpdate update,
        IProgress<HubUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        static bool SafeSegment(string value) => !string.IsNullOrEmpty(value) && value is not "." and not ".." &&
            value.Length <= 100 && !value.EndsWith('.') && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');
        if (!SafeSegment(update.Version) || !SafeSegment(update.Platform))
            throw new InvalidDataException("The update location metadata is invalid.");
        var updateDirectory = Path.Combine(updateRoot, update.Version, update.Platform);
        Directory.CreateDirectory(updateDirectory);
        if (!SafeSegment(update.Asset.AssetName) ||
            update.Asset.Sha256.Length != 64 || update.Asset.Size is < 1 or > HubPackageDownloader.MaximumPackageSize)
        {
            throw new InvalidDataException("The update asset metadata is invalid.");
        }

        var archivePath = Path.Combine(updateDirectory, Path.GetFileName(update.Asset.AssetName));
        var assetUrl = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(update.Tag)}/{Uri.EscapeDataString(update.Asset.AssetName)}";

        if (!await TryVerifyCachedAssetAsync(archivePath, update.Asset, progress, cancellationToken))
        {
            await HubPackageDownloader.DownloadAsync(httpClient, assetUrl, archivePath, update.Asset, progress, cancellationToken);
            progress?.Report(new HubUpdateProgress(HubUpdateStage.Verifying, update.Asset.Size, update.Asset.Size));
            await VerifyAssetAsync(archivePath, update.Asset, cancellationToken);
        }

        if (update.Platform == "win-x64-user")
        {
            if (!OperatingSystem.IsWindows() || !InstallationPaths.Current.Owns(AppContext.BaseDirectory))
                throw new InvalidOperationException("This update requires the per-user Hub installation.");
            var settings = new HubUserSettingsStore().Load(HubLocalization.DetectLanguage(System.Globalization.CultureInfo.CurrentUICulture));
            await UpdaterLaunch.StartAsync(archivePath, update.Version, settings.Language.ToString(), settings.Theme.ToString(), cancellationToken);
            return HubUpdateLaunchResult.ApplicationRestartInitiated;
        }

        progress?.Report(new HubUpdateProgress(HubUpdateStage.LaunchingInstaller, update.Asset.Size, update.Asset.Size));
        if (update.Platform.StartsWith("linux-", StringComparison.Ordinal))
        {
            progress?.Report(new HubUpdateProgress(HubUpdateStage.Installing, update.Asset.Size, update.Asset.Size));
        }

        return await systemPackageLauncher.OpenAsync(archivePath, cancellationToken);
    }

    private static async Task<bool> TryVerifyCachedAssetAsync(
        string path,
        HubReleaseAsset asset,
        IProgress<HubUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        progress?.Report(new HubUpdateProgress(HubUpdateStage.Verifying, asset.Size, asset.Size));
        try
        {
            await VerifyAssetAsync(path, asset, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static async Task VerifyAssetAsync(
        string path,
        HubReleaseAsset asset,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (info.Length != asset.Size)
        {
            throw new InvalidDataException("The downloaded update size does not match the release manifest.");
        }

        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        var actual = Convert.ToHexStringLower(hash);
        if (!string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The downloaded update checksum does not match the release manifest.");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lakona-Hub", CurrentApplicationVersion()));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string CurrentApplicationVersion()
    {
        var informational = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        return informational?.Split('+', 2)[0]
            ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3)
            ?? "0.0.0";
    }
}

internal static class HubPlatform
{
    public static string Current()
    {
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var value => throw new PlatformNotSupportedException($"Unsupported process architecture: {value}.")
        };
        if (OperatingSystem.IsWindows())
        {
            return $"win-{architecture}" + (InstallationPaths.Current.Owns(AppContext.BaseDirectory) ? "-user" : "");
        }

        if (OperatingSystem.IsMacOS())
        {
            return $"osx-{architecture}";
        }

        if (OperatingSystem.IsLinux())
        {
            return $"linux-{architecture}-{LinuxPackageFormat.Current()}";
        }

        throw new PlatformNotSupportedException("Lakona Hub updates support Windows, macOS, and Linux.");
    }

}

internal static class LinuxPackageFormat
{
    public static string Current() => Current(File.Exists, File.ReadAllText);

    internal static string Current(Func<string, bool> fileExists, Func<string, string> readAllText)
    {
        var isFlatpak = fileExists("/.flatpak-info");
        var osReleasePath = isFlatpak ? "/run/host/os-release" : "/etc/os-release";
        var osRelease = fileExists(osReleasePath) ? readAllText(osReleasePath) : string.Empty;
        return Detect(osRelease, path => fileExists(isFlatpak ? "/run/host" + path : path));
    }

    internal static string Detect(string osRelease, Func<string, bool> fileExists)
    {
        var values = osRelease
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(
                parts => parts[0],
                parts => parts[1].Trim().Trim('"', '\''),
                StringComparer.OrdinalIgnoreCase);
        var family = $"{values.GetValueOrDefault("ID")} {values.GetValueOrDefault("ID_LIKE")}";
        var identifiers = family
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToLowerInvariant());
        if (identifiers.Any(IsDebianFamily))
        {
            return "deb";
        }

        if (identifiers.Any(IsRpmFamily))
        {
            return "rpm";
        }

        if (identifiers.Contains("arch", StringComparer.Ordinal))
        {
            return "arch";
        }

        if (fileExists("/usr/bin/dpkg"))
        {
            return "deb";
        }

        if (fileExists("/usr/bin/rpm"))
        {
            return "rpm";
        }

        if (fileExists("/usr/bin/pacman"))
        {
            return "arch";
        }

        throw new PlatformNotSupportedException(
            "Lakona Hub updates require a Debian, RPM, or Arch Linux distribution family.");
    }

    private static bool IsDebianFamily(string value) => value is
        "debian" or "ubuntu" or "linuxmint" or "pop" or "elementary" or "zorin" or "kali" or "deepin";

    private static bool IsRpmFamily(string value) => value is
        "fedora" or "rhel" or "centos" or "rocky" or "almalinux" or "ol" or "suse" or "opensuse" or "sles";
}

internal interface IHubSystemPackageLauncher
{
    Task<HubUpdateLaunchResult> OpenAsync(string packagePath, CancellationToken cancellationToken);
}

internal sealed class HubSystemPackageLauncher : IHubSystemPackageLauncher
{
    private readonly WindowsUpdateHandoff windowsUpdateHandoff;

    public HubSystemPackageLauncher()
        : this(new WindowsUpdateHandoff())
    {
    }

    internal HubSystemPackageLauncher(WindowsUpdateHandoff windowsUpdateHandoff)
    {
        this.windowsUpdateHandoff = windowsUpdateHandoff;
    }

    public async Task<HubUpdateLaunchResult> OpenAsync(string packagePath, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            windowsUpdateHandoff.Start(packagePath);
            return HubUpdateLaunchResult.ApplicationRestartInitiated;
        }

        if (OperatingSystem.IsMacOS())
        {
            var startInfo = new ProcessStartInfo("open")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Environment.CurrentDirectory
            };
            startInfo.ArgumentList.Add(packagePath);
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not open the system package installer.");
            return HubUpdateLaunchResult.InstallerOpened;
        }

        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("System package installation is supported only on Windows, macOS, and Linux.");
        }

        var isFlatpak = File.Exists("/.flatpak-info");
        var installer = LinuxPackageInstaller.CreateStartInfo(packagePath, File.Exists, isFlatpak);
        await LinuxPackageInstaller.InstallAsync(installer, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        using var installedHub = Process.Start(LinuxPackageInstaller.CreateInstalledHubStartInfo(isFlatpak))
            ?? throw new InvalidOperationException("The updated Lakona Hub could not be started.");
        return HubUpdateLaunchResult.ApplicationRestartInitiated;
    }
}

internal sealed class WindowsUpdateHandoff
{
    private const string WorkerFileName = "Lakona.Hub.UpdateWorker.exe";
    private readonly IHubUpdateProcessFactory processFactory;
    private readonly int currentProcessId;
    private readonly string currentExecutablePath;
    private readonly Action<string, string> copyFile;

    public WindowsUpdateHandoff()
        : this(
            new SystemHubUpdateProcessFactory(),
            Environment.ProcessId,
            Environment.ProcessPath ?? throw new InvalidOperationException("The current Hub executable path is unavailable."),
            (source, destination) => File.Copy(source, destination, overwrite: true))
    {
    }

    internal WindowsUpdateHandoff(
        IHubUpdateProcessFactory processFactory,
        int currentProcessId,
        string currentExecutablePath,
        Action<string, string> copyFile)
    {
        this.processFactory = processFactory;
        this.currentProcessId = currentProcessId;
        this.currentExecutablePath = currentExecutablePath;
        this.copyFile = copyFile;
    }

    public void Start(string packagePath)
    {
        if (!string.Equals(Path.GetExtension(packagePath), ".msi", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsupported Windows Hub update package: {Path.GetFileName(packagePath)}.");
        }

        var packageDirectory = Path.GetDirectoryName(packagePath) ?? Environment.CurrentDirectory;
        var workerPath = Path.Combine(packageDirectory, WorkerFileName);
        copyFile(currentExecutablePath, workerPath);
        using var worker = processFactory.Start(
            WindowsUpdateWorker.CreateHandoffStartInfo(
                workerPath,
                currentProcessId,
                packagePath,
                currentExecutablePath))
            ?? throw new InvalidOperationException("The Windows update worker could not be started.");
    }
}

internal sealed record WindowsUpdateWorkerRequest(
    int ParentProcessId,
    string PackagePath,
    string InstalledApplicationPath);

internal static class WindowsUpdateWorker
{
    internal const string Command = "--apply-windows-update";

    public static bool TryParse(string[] args, out WindowsUpdateWorkerRequest? request)
    {
        request = null;
        if (args.Length != 4 ||
            !string.Equals(args[0], Command, StringComparison.Ordinal) ||
            !int.TryParse(args[1], out var parentProcessId) ||
            parentProcessId <= 0)
        {
            return false;
        }

        request = new WindowsUpdateWorkerRequest(
            parentProcessId,
            Path.GetFullPath(args[2]),
            Path.GetFullPath(args[3]));
        return true;
    }

    public static async Task<int> RunAsync(
        WindowsUpdateWorkerRequest request,
        IHubUpdateProcessFactory processFactory,
        CancellationToken cancellationToken)
    {
        await processFactory.WaitForExitAsync(request.ParentProcessId, cancellationToken);

        var installerExitCode = -1;
        try
        {
            using var installer = processFactory.Start(CreateInstallerStartInfo(request.PackagePath))
                ?? throw new InvalidOperationException("Windows Installer could not be started.");
            await installer.WaitForExitAsync(cancellationToken);
            installerExitCode = installer.ExitCode;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceError($"Windows Hub update installation failed: {ex.Message}");
        }

        using var installedHub = processFactory.Start(CreateInstalledApplicationStartInfo(request.InstalledApplicationPath));
        if (installedHub is null)
        {
            return installerExitCode == 0 ? -1 : installerExitCode;
        }

        return installerExitCode is 0 or 3010 ? 0 : installerExitCode;
    }

    internal static ProcessStartInfo CreateHandoffStartInfo(
        string workerPath,
        int parentProcessId,
        string packagePath,
        string installedApplicationPath)
    {
        var startInfo = new ProcessStartInfo(workerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Environment.CurrentDirectory
        };
        startInfo.ArgumentList.Add(Command);
        startInfo.ArgumentList.Add(parentProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(Path.GetFullPath(packagePath));
        startInfo.ArgumentList.Add(Path.GetFullPath(installedApplicationPath));
        return startInfo;
    }

    internal static ProcessStartInfo CreateInstallerStartInfo(string packagePath)
    {
        var startInfo = new ProcessStartInfo("msiexec.exe")
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Environment.CurrentDirectory
        };
        startInfo.ArgumentList.Add("/i");
        startInfo.ArgumentList.Add(Path.GetFullPath(packagePath));
        startInfo.ArgumentList.Add("/passive");
        startInfo.ArgumentList.Add("/norestart");
        startInfo.ArgumentList.Add("/log");
        startInfo.ArgumentList.Add(Path.GetFullPath(packagePath) + ".install.log");
        return startInfo;
    }

    internal static ProcessStartInfo CreateInstalledApplicationStartInfo(string installedApplicationPath) =>
        new(Path.GetFullPath(installedApplicationPath))
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installedApplicationPath) ?? Environment.CurrentDirectory
        };
}

internal interface IHubUpdateProcessFactory
{
    IHubUpdateProcess? Start(ProcessStartInfo startInfo);

    Task WaitForExitAsync(int processId, CancellationToken cancellationToken);
}

internal interface IHubUpdateProcess : IDisposable
{
    int ExitCode { get; }

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal sealed class SystemHubUpdateProcessFactory : IHubUpdateProcessFactory
{
    public IHubUpdateProcess? Start(ProcessStartInfo startInfo) =>
        Process.Start(startInfo) is { } process ? new SystemHubUpdateProcess(process) : null;

    public async Task WaitForExitAsync(int processId, CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (ArgumentException)
        {
            // The parent Hub exited before the worker opened its process handle.
        }
    }
}

internal sealed class SystemHubUpdateProcess(Process process) : IHubUpdateProcess
{
    public int ExitCode => process.ExitCode;

    public Task WaitForExitAsync(CancellationToken cancellationToken) => process.WaitForExitAsync(cancellationToken);

    public void Dispose() => process.Dispose();
}

internal static class LinuxPackageInstaller
{
    private const string InstalledHubPath = "/usr/bin/lakona-hub";
    private const int MaximumInstallerErrorLength = 640;

    internal static async Task InstallAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        startInfo.RedirectStandardError = true;
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not open the system package installer.");

        // Drain the pipe even when the diagnostic shown in the dialog has reached its limit.
        var error = new StringBuilder(MaximumInstallerErrorLength);
        var buffer = new char[1024];
        int read;
        while ((read = await process.StandardError.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            error.Append(buffer, 0, Math.Min(read, MaximumInstallerErrorLength - error.Length));
        }

        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            var detail = process.ExitCode == 126
                ? "System authorization was canceled."
                : error.ToString().Trim();
            var message = $"The Linux package installer exited with code {process.ExitCode}.";
            throw new InvalidOperationException(detail.Length == 0 ? message : $"{message}\n{detail}");
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string packagePath, Func<string, bool> fileExists, bool isFlatpak = false)
    {
        if (isFlatpak && !fileExists("/usr/bin/flatpak-spawn"))
        {
            throw new PlatformNotSupportedException("Flatpak Hub updates require flatpak-spawn with permission to run host commands.");
        }

        bool HostFileExists(string path) => fileExists(isFlatpak ? "/run/host" + path : path);
        const string policyKitPath = "/usr/bin/pkexec";
        if (!HostFileExists(policyKitPath))
        {
            throw new PlatformNotSupportedException(
                "Linux Hub updates require PolicyKit (pkexec) to request system package installation.");
        }

        var extension = Path.GetExtension(packagePath);
        var (packageManager, arguments) = extension switch
        {
            ".deb" => FindPackageManager(
                HostFileExists,
                ("/usr/bin/apt-get", new[] { "install", "--yes" })),
            ".rpm" => FindPackageManager(
                HostFileExists,
                ("/usr/bin/dnf5", new[] { "install", "--assumeyes" }),
                ("/usr/bin/dnf", new[] { "install", "--assumeyes" }),
                ("/usr/bin/yum", new[] { "install", "--assumeyes" }),
                ("/usr/bin/zypper", new[] { "--non-interactive", "install" })),
            ".zst" when packagePath.EndsWith(".pkg.tar.zst", StringComparison.Ordinal) => FindPackageManager(
                HostFileExists,
                ("/usr/bin/pacman", new[] { "-U", "--noconfirm" })),
            _ => throw new InvalidDataException(
                $"Unsupported Linux Hub update package: {Path.GetFileName(packagePath)}.")
        };

        var startInfo = new ProcessStartInfo(policyKitPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(packagePath) ?? Environment.CurrentDirectory
        };
        startInfo.ArgumentList.Add(packageManager);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(Path.GetFullPath(packagePath));
        return isFlatpak ? OnFlatpakHost(startInfo) : startInfo;
    }

    internal static ProcessStartInfo CreateInstalledHubStartInfo(bool isFlatpak = false)
    {
        var startInfo = new ProcessStartInfo(InstalledHubPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };
        return isFlatpak ? OnFlatpakHost(startInfo) : startInfo;
    }

    private static ProcessStartInfo OnFlatpakHost(ProcessStartInfo command)
    {
        var startInfo = new ProcessStartInfo("/usr/bin/flatpak-spawn")
        {
            UseShellExecute = false,
            WorkingDirectory = command.WorkingDirectory
        };
        startInfo.ArgumentList.Add("--host");
        startInfo.ArgumentList.Add("--directory=" + command.WorkingDirectory);
        startInfo.ArgumentList.Add(command.FileName);
        foreach (var argument in command.ArgumentList)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private static (string Path, string[] Arguments) FindPackageManager(
        Func<string, bool> fileExists,
        params (string Path, string[] Arguments)[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (fileExists(candidate.Path))
            {
                return candidate;
            }
        }

        throw new PlatformNotSupportedException(
            "No supported system package manager was found for this Linux update package.");
    }
}

internal static class HubVersionComparer
{
    public static bool Equals(string left, string right) => Compare(left, right) == 0;

    public static int Compare(string left, string right)
    {
        var leftVersion = Parse(left);
        var rightVersion = Parse(right);
        var versionComparison = leftVersion.Version.CompareTo(rightVersion.Version);
        if (versionComparison != 0)
        {
            return versionComparison;
        }

        if (leftVersion.PreRelease is null)
        {
            return rightVersion.PreRelease is null ? 0 : 1;
        }

        return rightVersion.PreRelease is null
            ? -1
            : string.Compare(leftVersion.PreRelease, rightVersion.PreRelease, StringComparison.OrdinalIgnoreCase);
    }

    private static (Version Version, string? PreRelease) Parse(string value)
    {
        var normalized = value.Trim().TrimStart('v', 'V');
        var parts = normalized.Split('-', 2);
        if (!Version.TryParse(parts[0], out var version))
        {
            throw new InvalidDataException($"Invalid Hub version: {value}.");
        }

        return (version, parts.Length == 2 ? parts[1] : null);
    }
}

internal static class HubInstallation
{
    public static string UpdateRoot()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localData, "Lakona", "Hub", "updates");
    }
}
