using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Lakona.ProjectSystem.Packaging.Hotfix;
using Lakona.ProjectSystem.Packaging.Server;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Packaging.Hotfix;

public sealed partial class HotfixPackageWriterTests
{
    [Fact]
    public async Task PackAsync_reads_the_build_tag_from_shared_props()
    {
        var root = CreateTempRoot();
        try
        {
            var appDirectory = Path.Combine(root, "Server", "App");
            var hotfixDirectory = Path.Combine(root, "Server", "Hotfix");
            Directory.CreateDirectory(appDirectory);
            Directory.CreateDirectory(hotfixDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(root, "Server", "BuildTag.props"),
                """
                <Project>
                  <PropertyGroup>
                    <LakonaBuildTag>AgarDev</LakonaBuildTag>
                  </PropertyGroup>
                </Project>
                """,
                TestContext.Current.CancellationToken);
            var hotfixProject = Path.Combine(hotfixDirectory, "Server.Hotfix.csproj");
            await File.WriteAllTextAsync(
                hotfixProject,
                """
                <Project>
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>Server.Hotfix</AssemblyName>
                  </PropertyGroup>
                </Project>
                """,
                TestContext.Current.CancellationToken);
            var runner = new FakeDotNetCommandRunner(async (arguments, cancellationToken) =>
            {
                Assert.Equal("publish", arguments[0]);
                var output = arguments[Array.IndexOf(arguments.ToArray(), "-o") + 1];
                Directory.CreateDirectory(output);
                await File.WriteAllBytesAsync(Path.Combine(output, "Server.Hotfix.dll"), BuildIdentityTests.Compile("Server.Hotfix", "AgarDev"), cancellationToken);
                return new DotNetCommandResult(0, "", "");
            });

            var zipPath = await new HotfixPackageWriter(runner).PackAsync(
                hotfixProject,
                Path.Combine(root, "packages"),
                "Release",
                "v1",
                TestContext.Current.CancellationToken);

            using var archive = ZipFile.OpenRead(zipPath);
            await using var manifestStream = archive.GetEntry("hotfix.json")!.Open();
            var manifest = await JsonSerializer.DeserializeAsync<HotfixPackageManifest>(
                manifestStream,
                HotfixJson.Options,
                TestContext.Current.CancellationToken);
            Assert.Equal("AgarDev", manifest?.BuildTag);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1.0.0+legacy-commit")]
    public async Task WritePackageAsync_creates_manifest_and_checksums(string? toolVersion)
    {
        var root = CreateTempRoot();
        try
        {
            var buildOutput = Path.Combine(root, "build");
            var packages = Path.Combine(root, "packages");
            Directory.CreateDirectory(buildOutput);
            await File.WriteAllTextAsync(Path.Combine(buildOutput, "Server.Hotfix.dll"), "dll", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(buildOutput, "Server.Hotfix.deps.json"), "{}", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(buildOutput, "Luban.Runtime.dll"), "dependency", TestContext.Current.CancellationToken);
            var nativeDirectory = Path.Combine(buildOutput, "runtimes", "linux-x64", "native");
            Directory.CreateDirectory(nativeDirectory);
            await File.WriteAllTextAsync(Path.Combine(nativeDirectory, "libexample.so"), "native", TestContext.Current.CancellationToken);

            var zipPath = await new HotfixPackageWriter(toolVersion: toolVersion).WritePackageAsync(
                buildOutput,
                packages,
                "Server.Hotfix",
                "net10.0",
                "Release1",
                "20260612-153045Z",
                new DateTimeOffset(2026, 6, 12, 15, 30, 45, TimeSpan.Zero),
                TestContext.Current.CancellationToken);

            Assert.Equal(
                Path.Combine(packages, "Server.Hotfix-Release1-20260612-153045Z.zip"),
                zipPath);
            Assert.True(File.Exists(zipPath));
            var installRoot = Path.Combine(root, "installed");
            var installedVersion = await new HotfixPackageInstaller().InstallAsync(zipPath, installRoot, TestContext.Current.CancellationToken);
            var installed = Path.Combine(installRoot, "versions", installedVersion);
            Assert.Equal("dependency", await File.ReadAllTextAsync(Path.Combine(installed, "Luban.Runtime.dll"), TestContext.Current.CancellationToken));
            Assert.Equal("native", await File.ReadAllTextAsync(Path.Combine(installed, "runtimes", "linux-x64", "native", "libexample.so"), TestContext.Current.CancellationToken));
            using var archive = ZipFile.OpenRead(zipPath);
            Assert.Contains(archive.Entries, entry => entry.FullName == "hotfix.json");
            Assert.Contains(archive.Entries, entry => entry.FullName == "checksums.sha256");

            var manifestEntry = archive.GetEntry("hotfix.json")!;
            await using var manifestStream = manifestEntry.Open();
            var manifest = await JsonSerializer.DeserializeAsync<HotfixPackageManifest>(
                manifestStream,
                HotfixJson.Options,
                TestContext.Current.CancellationToken);
            Assert.Equal("20260612-153045Z", manifest?.Version);
            Assert.Equal("Server.Hotfix.dll", manifest?.Assembly);
            Assert.Equal("Release1", manifest?.BuildTag);
            if (toolVersion is not null) Assert.Equal(toolVersion, manifest?.ToolVersion);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WritePackageAsync_uses_the_canonical_hotfix_artifact_kind_for_custom_assembly_names()
    {
        var root = CreateTempRoot();
        try
        {
            var buildOutput = Path.Combine(root, "build");
            var packages = Path.Combine(root, "packages");
            Directory.CreateDirectory(buildOutput);
            await File.WriteAllTextAsync(
                Path.Combine(buildOutput, "Custom.Hotfix.dll"),
                "dll",
                TestContext.Current.CancellationToken);

            var zipPath = await new HotfixPackageWriter().WritePackageAsync(
                buildOutput,
                packages,
                "Custom.Hotfix",
                "net10.0",
                "Release1",
                "20260612-153045Z",
                new DateTimeOffset(2026, 6, 12, 15, 30, 45, TimeSpan.Zero),
                TestContext.Current.CancellationToken);

            Assert.Equal(
                Path.Combine(packages, "Server.Hotfix-Release1-20260612-153045Z.zip"),
                zipPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WritePackageAsync_rejects_an_existing_target_package()
    {
        var root = CreateTempRoot();
        try
        {
            var buildOutput = Path.Combine(root, "build");
            var packages = Path.Combine(root, "packages");
            Directory.CreateDirectory(buildOutput);
            await File.WriteAllTextAsync(
                Path.Combine(buildOutput, "Server.Hotfix.dll"),
                "first",
                TestContext.Current.CancellationToken);
            var writer = new HotfixPackageWriter();
            var firstPath = await writer.WritePackageAsync(
                buildOutput,
                packages,
                "Server.Hotfix",
                "net10.0",
                "Release1",
                "20260612-153045Z",
                new DateTimeOffset(2026, 6, 12, 15, 30, 45, TimeSpan.Zero),
                TestContext.Current.CancellationToken);
            var firstBytes = await File.ReadAllBytesAsync(
                firstPath,
                TestContext.Current.CancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => writer.WritePackageAsync(
                    buildOutput,
                    packages,
                    "Server.Hotfix",
                    "net10.0",
                    "Release1",
                    "20260612-153045Z",
                    new DateTimeOffset(2026, 6, 12, 15, 30, 45, TimeSpan.Zero),
                    TestContext.Current.CancellationToken));

            Assert.Contains("already exists", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                firstBytes,
                await File.ReadAllBytesAsync(firstPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_writes_ready_and_rejects_changed_existing_version()
    {
        var root = CreateTempRoot();
        try
        {
            var writer = new HotfixPackageWriter();
            var firstBuild = Path.Combine(root, "first-build");
            var secondBuild = Path.Combine(root, "second-build");
            var packages = Path.Combine(root, "packages");
            var secondPackages = Path.Combine(root, "second-packages");
            var installRoot = Path.Combine(root, "hotfix");
            Directory.CreateDirectory(firstBuild);
            Directory.CreateDirectory(secondBuild);
            await File.WriteAllTextAsync(Path.Combine(firstBuild, "Server.Hotfix.dll"), "first", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(secondBuild, "Server.Hotfix.dll"), "second", TestContext.Current.CancellationToken);

            var firstZip = await writer.WritePackageAsync(
                firstBuild,
                packages,
                "Server.Hotfix",
                "net10.0",
                "tag",
                "20260612-153045Z",
                DateTimeOffset.UtcNow,
                TestContext.Current.CancellationToken);
            var version = await new HotfixPackageInstaller().InstallAsync(firstZip, installRoot, TestContext.Current.CancellationToken);
            Assert.Equal("20260612-153045Z", version);
            Assert.True(File.Exists(Path.Combine(installRoot, "versions", version, "READY")));

            var reinstalled = await new HotfixPackageInstaller().InstallAsync(firstZip, installRoot, TestContext.Current.CancellationToken);
            Assert.Equal(version, reinstalled);

            var secondZip = await writer.WritePackageAsync(
                secondBuild,
                secondPackages,
                "Server.Hotfix",
                "net10.0",
                "tag",
                "20260612-153045Z",
                DateTimeOffset.UtcNow,
                TestContext.Current.CancellationToken);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(secondZip, installRoot, TestContext.Current.CancellationToken));
            Assert.Contains("different content", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(version, exception.Message);
            Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(installRoot, "versions", version, "Server.Hotfix.dll"), TestContext.Current.CancellationToken));
            Assert.True(File.Exists(Path.Combine(installRoot, "versions", version, "READY")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("Server.Hotfix.dll")]
    public async Task Reinstall_rejects_and_preserves_a_damaged_installation(string damagedFile)
    {
        var root = CreateTempRoot();
        try
        {
            const string version = "20260612-153045Z";
            var token = TestContext.Current.CancellationToken;
            var zip = await WritePackageWithVersionAsync(root, version);
            var installer = new HotfixPackageInstaller();
            var installRoot = Path.Combine(root, "hotfix");
            await installer.InstallAsync(zip, installRoot, token);
            var path = Path.Combine(installRoot, "versions", version, damagedFile);
            if (damagedFile == "READY")
                File.Delete(path);
            else
                await File.WriteAllTextAsync(path, "corrupt", token);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(zip, installRoot, token));
            Assert.Contains(version, error.Message);
            Assert.Contains(damagedFile, error.Message);
            if (damagedFile == "READY")
                Assert.False(File.Exists(path));
            else
                Assert.Equal("corrupt", await File.ReadAllTextAsync(path, token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"..\outside")]
    [InlineData("nested/version")]
    public async Task InstallAsync_rejects_manifest_version_that_escapes_hotfix_root(string version)
    {
        var root = CreateTempRoot();
        try
        {
            var zip = await WritePackageWithVersionAsync(root, version);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<ArgumentException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("version", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(Path.Combine(root, "outside")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_absolute_manifest_version()
    {
        var root = CreateTempRoot();
        try
        {
            var absoluteVersion = Path.Combine(Path.GetTempPath(), "LakonaHotfixOutside", Guid.NewGuid().ToString("N"));
            var zip = await WritePackageWithVersionAsync(root, absoluteVersion);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<ArgumentException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("version", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(absoluteVersion));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_empty_checksum_file()
    {
        var root = CreateTempRoot();
        try
        {
            var zip = await WritePackageWithChecksumLinesAsync(root, []);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("empty", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_checksum_file_that_omits_manifest_assembly()
    {
        var root = CreateTempRoot();
        try
        {
            var staging = await CreatePackageStagingAsync(root, "20260612-153045Z");
            var hotfixHash = await Sha256Async(Path.Combine(staging, "hotfix.json"));
            var zip = await ZipPackageAsync(root, staging, [$"{hotfixHash} hotfix.json"]);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("Server.Hotfix.dll", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("aabbcc ..\\outside.dll")]
    [InlineData("aabbcc ../outside.dll")]
    public async Task InstallAsync_rejects_checksum_paths_outside_package_directory(string line)
    {
        var root = CreateTempRoot();
        try
        {
            var zip = await WritePackageWithChecksumLinesAsync(root, [line]);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("path", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_duplicate_checksum_entries()
    {
        var root = CreateTempRoot();
        try
        {
            var staging = await CreatePackageStagingAsync(root, "20260612-153045Z");
            var dllHash = await Sha256Async(Path.Combine(staging, "Server.Hotfix.dll"));
            var zip = await ZipPackageAsync(root, staging, [$"{dllHash} Server.Hotfix.dll", $"{dllHash} Server.Hotfix.dll"]);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("Duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_extra_package_files_missing_from_checksums()
    {
        var root = CreateTempRoot();
        try
        {
            var staging = await CreatePackageStagingAsync(root, "20260612-153045Z");
            await File.WriteAllTextAsync(Path.Combine(staging, "unlisted.txt"), "extra", TestContext.Current.CancellationToken);

            var manifestHash = await Sha256Async(Path.Combine(staging, "hotfix.json"));
            var dllHash = await Sha256Async(Path.Combine(staging, "Server.Hotfix.dll"));
            var zip = await ZipPackageAsync(
                root,
                staging,
                [$"{manifestHash} hotfix.json", $"{dllHash} Server.Hotfix.dll"]);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("checksum", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("unlisted.txt", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_rejects_ready_marker_missing_from_checksums()
    {
        var root = CreateTempRoot();
        try
        {
            var staging = await CreatePackageStagingAsync(root, "20260612-153045Z");
            await File.WriteAllTextAsync(Path.Combine(staging, "READY"), "", TestContext.Current.CancellationToken);

            var manifestHash = await Sha256Async(Path.Combine(staging, "hotfix.json"));
            var dllHash = await Sha256Async(Path.Combine(staging, "Server.Hotfix.dll"));
            var zip = await ZipPackageAsync(
                root,
                staging,
                [$"{manifestHash} hotfix.json", $"{dllHash} Server.Hotfix.dll"]);
            var installRoot = Path.Combine(root, "hotfix");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await new HotfixPackageInstaller().InstallAsync(zip, installRoot, TestContext.Current.CancellationToken));

            Assert.Contains("READY", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "LakonaHotfixPackageWriterTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<string> WritePackageWithVersionAsync(string root, string version)
    {
        var staging = await CreatePackageStagingAsync(root, version);

        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(staging).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var hash = await Sha256Async(file);
            lines.Add($"{hash} {Path.GetFileName(file)}");
        }

        return await ZipPackageAsync(root, staging, lines);
    }

    private static async Task<string> WritePackageWithChecksumLinesAsync(string root, IReadOnlyList<string> checksumLines)
    {
        var staging = await CreatePackageStagingAsync(root, "20260612-153045Z");
        return await ZipPackageAsync(root, staging, checksumLines);
    }

    private static async Task<string> CreatePackageStagingAsync(string root, string version)
    {
        var staging = Path.Combine(root, "staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);

        var manifest = new HotfixPackageManifest(
            version,
            DateTimeOffset.UtcNow,
            "Server.Hotfix.dll",
            "net10.0",
            "tag",
            "test");
        await File.WriteAllTextAsync(
            Path.Combine(staging, "hotfix.json"),
            JsonSerializer.Serialize(manifest, HotfixJson.Options),
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(staging, "Server.Hotfix.dll"), "dll", TestContext.Current.CancellationToken);
        return staging;
    }

    private static async Task<string> ZipPackageAsync(string root, string staging, IReadOnlyList<string> checksumLines)
    {
        var packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(packages);
        await File.WriteAllLinesAsync(Path.Combine(staging, "checksums.sha256"), checksumLines, TestContext.Current.CancellationToken);

        var zip = Path.Combine(packages, "package.zip");
        if (File.Exists(zip))
        {
            File.Delete(zip);
        }

        ZipFile.CreateFromDirectory(staging, zip);
        Directory.Delete(staging, recursive: true);
        return zip;
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, TestContext.Current.CancellationToken)).ToLowerInvariant();
    }

    private sealed class FakeDotNetCommandRunner(
        Func<IReadOnlyList<string>, CancellationToken, Task<DotNetCommandResult>> callback) :
        IDotNetCommandRunner
    {
        public Task<DotNetCommandResult> RunAsync(
            string workingDirectory,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            callback(arguments, cancellationToken);
    }
}
