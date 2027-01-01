using System.Diagnostics;
using Lakona.ProjectSystem;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class ProjectPackagingFormTests
{
    [Theory]
    [InlineData("Server", "server")]
    [InlineData("Server", "hotfix")]
    [InlineData("Backend", "server")]
    [InlineData("Backend", "hotfix")]
    public async Task Packaging_and_tag_edits_use_the_inspected_server_directory(string directoryName, string kind)
    {
        var root = CreateProjectRoot(nameof(Packaging_and_tag_edits_use_the_inspected_server_directory));
        try
        {
            var serverDirectory = Path.Combine(root, directoryName);
            if (directoryName != "Server") Directory.Move(Path.Combine(root, "Server"), serverDirectory);
            var packager = new RecordingPackager();
            using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root), packager,
                artifactFolderLauncher: new RecordingArtifactFolderLauncher());

            form.BuildTag = "Updated2";
            Assert.True(form.CanPackage, form.BuildTagStatus);
            Assert.Equal("Updated2", new LakonaProjectInspector().Inspect(root).BuildTag);
            Assert.Equal(Path.Combine(serverDirectory, "Build"), form.OutputDirectory);
            form.SelectedKind = form.KindOptions.Single(option => option.Id == kind);
            var customOutput = Path.Combine(root, "release-output");
            form.OutputDirectory = customOutput;
            await form.PackageAsync(TestContext.Current.CancellationToken);

            Assert.True(form.HasArtifact, form.StatusText);
            Assert.NotNull(packager.Request);
            Assert.Equal(Path.Combine(serverDirectory, "App", "Server.App.csproj"), packager.Request.ServerProjectPath);
            Assert.Equal(Path.Combine(serverDirectory, "Hotfix", "Server.Hotfix.csproj"), packager.Request.HotfixProjectPath);
            Assert.Equal(customOutput, packager.Request.OutputDirectory);
            if (directoryName != "Server") Assert.False(Directory.Exists(Path.Combine(root, "Server")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Unrecognized_server_directory_blocks_edits_and_packaging()
    {
        var root = CreateProjectRoot(nameof(Unrecognized_server_directory_blocks_edits_and_packaging));
        try
        {
            // A props file alone does not identify a server project.
            File.Delete(Path.Combine(root, "Server", "Hotfix", "Server.Hotfix.csproj"));
            var tagPath = Path.Combine(root, "Server", "BuildTag.props");
            var original = File.ReadAllText(tagPath);
            using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root),
                localization: new HubLocalization(HubLanguage.English));

            form.BuildTag = "MustNotSave";

            Assert.Equal(original, File.ReadAllText(tagPath));
            Assert.False(form.CanPackage);
            Assert.Contains("server directory", form.BuildTagStatus, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<InvalidOperationException>(() => form.CreateRequest());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Build_tag_cannot_change_during_packaging()
    {
        var root = CreateProjectRoot(nameof(Build_tag_cannot_change_during_packaging));
        var packager = new RecordingPackager();
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root), packager,
            artifactFolderLauncher: new RecordingArtifactFolderLauncher());
        form.BuildTag = "Saved2";
        packager.OnPack = () =>
        {
            Assert.True(form.IsPackaging);
            form.BuildTag = "Blocked3";
            Assert.Equal("Saved2", form.BuildTag);
            Assert.Equal("Saved2", new LakonaProjectInspector().Inspect(root).BuildTag);
        };
        await form.PackageAsync(TestContext.Current.CancellationToken);
        Assert.True(form.HasArtifact);
        form.BuildTag = "Next4";
        Assert.Equal("Next4", new LakonaProjectInspector().Inspect(root).BuildTag);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n")]
    public void Editing_build_tag_saves_immediately_and_preserves_other_props(string declaration)
    {
        var root = CreateProjectRoot(nameof(Editing_build_tag_saves_immediately_and_preserves_other_props));
        var path = CreateInspectableProject(root, "Before");
        var original = declaration + "<Project>\n  <!--keep-->\n  <PropertyGroup>\n    <Other>unchanged</Other>\n    <LakonaBuildTag>Before</LakonaBuildTag>\n  </PropertyGroup>\n</Project>";
        File.WriteAllText(path, original);
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root));
        form.BuildTag = "After2";
        Assert.Equal("After2", new LakonaProjectInspector().Inspect(root).BuildTag);
        Assert.Contains("<!--keep-->", File.ReadAllText(path));
        Assert.Contains("<Other>unchanged</Other>", File.ReadAllText(path));
        Assert.Equal(original.Replace(">Before<", ">After2<", StringComparison.Ordinal), File.ReadAllText(path));
        Assert.True(form.CanPackage);
        using var reopened = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root));
        Assert.Equal("After2", reopened.BuildTag);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Release-2")]
    [InlineData("版本2")]
    [InlineData(" A2")]
    public void Invalid_edits_preserve_saved_tag_and_block_packaging(string value)
    {
        var root = CreateProjectRoot(nameof(Invalid_edits_preserve_saved_tag_and_block_packaging));
        var path = CreateInspectableProject(root, "Before");
        var original = File.ReadAllText(path);
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root));
        form.BuildTag = value;
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(form.CanPackage);
        Assert.Throws<InvalidOperationException>(() => form.CreateRequest());
        form.BuildTag = new string('A', 65);
        Assert.False(form.CanPackage);
        Assert.Equal(original, File.ReadAllText(path));
        form.BuildTag = new string('A', 64);
        Assert.True(form.CanPackage);
        Assert.Equal(form.BuildTag, new LakonaProjectInspector().Inspect(root).BuildTag);
    }

    [Fact]
    public void Packaging_rechecks_the_displayed_tag_and_rejects_stale_edits()
    {
        var root = CreateProjectRoot(nameof(Packaging_rechecks_the_displayed_tag_and_rejects_stale_edits));
        var path = CreateInspectableProject(root, "Before");
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root));
        var request = form.CreateRequest();
        Assert.Equal("Before", request.ExpectedBuildTag);
        File.WriteAllText(path, File.ReadAllText(path).Replace("Before", "External"));
        Assert.False(form.CanPackage);
        Assert.Equal(form.Text.BuildTagChanged, form.BuildTagStatus);
        Assert.Throws<InvalidOperationException>(form.CreateRequest);
        form.BuildTag = "Local";
        Assert.Contains("External", File.ReadAllText(path));
        Assert.False(form.CanPackage);
    }

    [Fact]
    public void Save_failure_is_visible_and_blocks_packaging_until_a_successful_edit()
    {
        var root = CreateProjectRoot(nameof(Save_failure_is_visible_and_blocks_packaging_until_a_successful_edit));
        var path = CreateInspectableProject(root, "Before");
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root), localization: new HubLocalization(HubLanguage.English));
        File.Delete(path);
        form.BuildTag = "After";
        Assert.StartsWith("Save failed:", form.BuildTagStatus);
        Assert.False(form.CanPackage);
        CreateInspectableProject(root, "Before");
        form.BuildTag = "Recovered";
        Assert.True(form.CanPackage);
        Assert.Equal("Saved", form.BuildTagStatus);
        Assert.Equal("Recovered", new LakonaProjectInspector().Inspect(root).BuildTag);
    }

    [Fact]
    public void Opening_the_form_refreshes_the_build_tag_from_the_project()
    {
        var projectRoot = CreateProjectRoot(nameof(Opening_the_form_refreshes_the_build_tag_from_the_project));
        var buildTagPath = CreateInspectableProject(projectRoot, "Agar1");
        var cachedInspection = new LakonaProjectInspector().Inspect(projectRoot);

        File.WriteAllText(
            buildTagPath,
            "<Project><PropertyGroup><LakonaBuildTag>Agar2</LakonaBuildTag></PropertyGroup></Project>");
        var refreshedInspection = new LakonaProjectInspector().Inspect(projectRoot);

        using var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            new RecordingPackager(),
            new HubLocalization(HubLanguage.English));

        Assert.Equal("Agar1", cachedInspection.BuildTag);
        Assert.Equal("Agar2", refreshedInspection.BuildTag);
        Assert.Equal("Agar2", form.BuildTag);
    }

    [Fact]
    public async Task PackageAsync_keeps_success_when_the_shell_launch_returns_no_process_handle()
    {
        var projectRoot = CreateProjectRoot(nameof(PackageAsync_keeps_success_when_the_shell_launch_returns_no_process_handle));
        var artifactFolder = Path.Combine(projectRoot, "artifacts", "server");
        Directory.CreateDirectory(artifactFolder);
        ProcessStartInfo? launch = null;
        var launcher = new SystemArtifactFolderLauncher(startInfo =>
        {
            launch = startInfo;
            return null;
        });
        var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            new RecordingPackager(),
            new HubLocalization(HubLanguage.English),
            artifactFolderLauncher: launcher);

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(launch);
        Assert.Equal(artifactFolder, launch.FileName);
        Assert.True(launch.UseShellExecute);
        Assert.True(form.HasArtifact);
        Assert.Equal("Package created successfully.", form.StatusText);
    }

    [Fact]
    public async Task PackageAsync_builds_the_selected_server_package_and_exposes_its_artifact()
    {
        var projectRoot = CreateProjectRoot(nameof(PackageAsync_builds_the_selected_server_package_and_exposes_its_artifact));
        CreateInspectableProject(projectRoot, "Release1");
        var dotNetExecutablePath = CreateDotNetExecutablePath(projectRoot);
        var packager = new RecordingPackager();
        var folderLauncher = new RecordingArtifactFolderLauncher();
        var form = new ProjectPackagingForm(
            projectRoot,
            dotNetExecutablePath,
            packager,
            new HubLocalization(HubLanguage.English),
            folderLauncher);

        form.SelectedRuntime = form.RuntimeOptions.Single(option => option.Id == "linux-arm64");
        form.SelectedConfiguration = form.ConfigurationOptions.Single(option => option.Id == "Debug");

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(packager.Request);
        Assert.Equal(LakonaPackageKind.Server, packager.Request.Kind);
        Assert.Equal("linux-arm64", packager.Request.RuntimeIdentifier);
        Assert.Equal("Debug", packager.Request.Configuration);
        Assert.Equal(Path.Combine(projectRoot, "Server", "Build"), packager.Request.OutputDirectory);
        Assert.Equal("Release1", form.BuildTag);
        Assert.Equal(dotNetExecutablePath, packager.Request.DotNetExecutablePath);
        Assert.False(form.IsPackaging);
        Assert.True(form.HasArtifact);
        Assert.Equal(
            Path.Combine(projectRoot, "artifacts", "server", "server.zip"),
            form.ArtifactPath);
        Assert.Equal(form.ArtifactPath, folderLauncher.OpenedArtifactPath);
        Assert.Equal("Package created successfully.", form.StatusText);
    }

    [Fact]
    public void CreateRequest_uses_the_selected_artifact_output_directory()
    {
        var projectRoot = CreateProjectRoot(nameof(CreateRequest_uses_the_selected_artifact_output_directory));
        var outputDirectory = Path.Combine(projectRoot, "release-artifacts");
        using var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            new RecordingPackager(),
            new HubLocalization(HubLanguage.English));

        form.OutputDirectory = $"  {outputDirectory}  ";

        var request = form.CreateRequest();

        Assert.Equal(outputDirectory, request.OutputDirectory);
    }

    [Fact]
    public async Task PackageAsync_opens_the_artifact_folder_after_success()
    {
        var projectRoot = CreateProjectRoot(nameof(PackageAsync_opens_the_artifact_folder_after_success));
        var folderLauncher = new RecordingArtifactFolderLauncher();
        var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            new RecordingPackager(),
            new HubLocalization(HubLanguage.English),
            artifactFolderLauncher: folderLauncher);

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            Path.Combine(projectRoot, "artifacts", "server", "server.zip"),
            folderLauncher.OpenedArtifactPath);
    }

    [Fact]
    public async Task Folder_failure_preserves_the_package_and_does_not_publish_a_build_failure()
    {
        var root = CreateProjectRoot(nameof(Folder_failure_preserves_the_package_and_does_not_publish_a_build_failure));
        var launcher = new RecordingArtifactFolderLauncher { Error = new IOException("Explorer unavailable\nDetails") };
        var calls = 0;
        var packager = new RecordingPackager { OnPack = () => calls++ };
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root), packager,
            new HubLocalization(HubLanguage.English), launcher,
            new FileFailureLogStore(Path.Combine(root, "logs"), "package"));

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.True(form.HasArtifact);
        Assert.Equal(form.ArtifactPath, launcher.OpenedArtifactPath);
        Assert.StartsWith(form.Text.PackageSucceeded, form.StatusText, StringComparison.Ordinal);
        Assert.Contains("Explorer unavailable", form.StatusText, StringComparison.Ordinal);
        Assert.DoesNotContain("Details", form.StatusText, StringComparison.Ordinal);
        Assert.False(form.HasFailureLog);
        launcher.Error = null;
        form.OpenArtifactFolder();
        Assert.Equal(form.Text.PackageSucceeded, form.StatusText);
        Assert.Equal(2, launcher.Calls);
        form.Dispose();
        form.OpenArtifactFolder();
        Assert.Equal(2, launcher.Calls);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Selecting_hotfix_hides_and_omits_the_runtime()
    {
        var projectRoot = CreateProjectRoot(nameof(Selecting_hotfix_hides_and_omits_the_runtime));
        var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            new RecordingPackager(),
            new HubLocalization(HubLanguage.English));

        form.SelectedKind = form.KindOptions.Single(option => option.Id == "hotfix");

        var request = form.CreateRequest();

        Assert.False(form.ShowsRuntime);
        Assert.Equal(LakonaPackageKind.Hotfix, request.Kind);
        Assert.Null(request.RuntimeIdentifier);
    }

    [Fact]
    public async Task PackageAsync_reports_failure_and_allows_retry()
    {
        var projectRoot = CreateProjectRoot(nameof(PackageAsync_reports_failure_and_allows_retry));
        var packager = new RecordingPackager
        {
            Error = new InvalidOperationException("publish failed")
        };
        var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            packager,
            new HubLocalization(HubLanguage.English),
            new RecordingArtifactFolderLauncher(),
            new FileFailureLogStore(Path.Combine(projectRoot, "hub-logs"), "package"));

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.False(form.IsPackaging);
        Assert.False(form.HasArtifact);
        Assert.True(form.CanPackage);
        Assert.Equal("Packaging failed: publish failed", form.StatusText);
    }

    [Fact]
    public async Task PackageAsync_collapses_failure_details_into_a_log_file_that_can_be_opened()
    {
        var projectRoot = CreateProjectRoot(nameof(PackageAsync_collapses_failure_details_into_a_log_file_that_can_be_opened));
        var fullFailure = $"dotnet publish failed.{Environment.NewLine}正在还原项目…{Environment.NewLine}详细错误";
        var packager = new RecordingPackager
        {
            Error = new InvalidOperationException(fullFailure)
        };
        var folderLauncher = new RecordingArtifactFolderLauncher();
        var logDirectory = Path.Combine(projectRoot, "hub-logs");
        var form = new ProjectPackagingForm(
            projectRoot,
            CreateDotNetExecutablePath(projectRoot),
            packager,
            new HubLocalization(HubLanguage.SimplifiedChinese),
            folderLauncher,
            new FileFailureLogStore(logDirectory, "package"));

        await form.PackageAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(Environment.NewLine, form.StatusText, StringComparison.Ordinal);
        Assert.Contains("dotnet publish failed.", form.StatusText, StringComparison.Ordinal);
        Assert.True(form.HasFailureLog);
        Assert.NotNull(form.FailureLogPath);
        Assert.True(File.Exists(form.FailureLogPath));
        Assert.Contains("正在还原项目…", await File.ReadAllTextAsync(form.FailureLogPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        form.OpenFailureLogFolder();

        Assert.Equal(form.FailureLogPath, folderLauncher.OpenedArtifactPath);
    }

    [Fact]
    public void FileFailureLogStore_retains_only_the_latest_twenty_logs()
    {
        var logDirectory = Path.Combine(
            CreateProjectRoot(nameof(FileFailureLogStore_retains_only_the_latest_twenty_logs)),
            "hub-logs");
        var store = new FileFailureLogStore(logDirectory, "package");
        var creation = new FileFailureLogStore(logDirectory, "creation");

        for (var index = 0; index < 21; index++)
        {
            store.WriteFailureLog($"failure {index}");
            creation.WriteFailureLog($"creation failure {index}");
        }

        Assert.Equal(20, Directory.GetFiles(logDirectory, "package-*.log").Length);
        Assert.Equal(20, Directory.GetFiles(logDirectory, "creation-*.log").Length);
    }

    [Theory]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(true, "success")]
    [InlineData(true, "failure")]
    public async Task Pending_package_finishes_after_cancel_or_form_close(bool close, string outcome)
    {
        var root = CreateProjectRoot(nameof(Pending_package_finishes_after_cancel_or_form_close));
        var packager = new PendingPackager();
        var launcher = new RecordingArtifactFolderLauncher();
        using var form = new ProjectPackagingForm(root, CreateDotNetExecutablePath(root), packager,
            new HubLocalization(HubLanguage.English), launcher);
        var operation = form.PackageAsync(TestContext.Current.CancellationToken);
        Assert.True(form.IsPackaging);
        if (close) form.Dispose();
        else form.Cancel();
        Assert.True(packager.Token.IsCancellationRequested);
        var changes = new List<string?>();
        form.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        packager.Progress!.Report(new LakonaPackageProgress(LakonaPackageStage.Building, "late progress"));
        switch (outcome)
        {
            case "cancel": packager.Completion.SetCanceled(packager.Token); break;
            case "failure": packager.Completion.SetException(new IOException("late failure")); break;
            default: packager.Completion.SetResult(new LakonaPackageResult(LakonaPackageKind.Server,
                Path.Combine(root, "server.zip"), null, "Release", "version")); break;
        }
        await operation;
        Assert.Null(launcher.OpenedArtifactPath);
        Assert.False(form.HasArtifact);
        Assert.False(form.HasFailureLog);
        Assert.False(form.IsPackaging);
        if (close) Assert.Empty(changes);
        else
        {
            Assert.True(form.CanPackage);
            Assert.Equal(form.Text.PackageCanceled, form.StatusText);
        }
    }

    private sealed class PendingPackager : ILakonaProjectPackager
    {
        public CancellationToken Token { get; private set; }
        public IProgress<LakonaPackageProgress>? Progress { get; private set; }
        public TaskCompletionSource<LakonaPackageResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<LakonaPackageResult> PackAsync(LakonaPackageRequest request,
            IProgress<LakonaPackageProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            Progress = progress;
            return Completion.Task;
        }
    }

    private static string CreateProjectRoot(string testName)
    {
        var root = Path.Combine(Path.GetTempPath(), nameof(ProjectPackagingFormTests), testName, Guid.NewGuid().ToString("N"));
        CreateInspectableProject(root, "Release1");
        return root;
    }

    private static string CreateInspectableProject(string projectRoot, string buildTag)
    {
        var hotfixDirectory = Path.Combine(projectRoot, "Server", "Hotfix");
        Directory.CreateDirectory(hotfixDirectory);
        File.WriteAllText(Path.Combine(hotfixDirectory, "Server.Hotfix.csproj"), "<Project />");
        var buildTagPath = Path.Combine(projectRoot, "Server", "BuildTag.props");
        File.WriteAllText(
            buildTagPath,
            $"<Project><PropertyGroup><LakonaBuildTag>{buildTag}</LakonaBuildTag></PropertyGroup></Project>");
        return buildTagPath;
    }

    private static string CreateDotNetExecutablePath(string projectRoot) =>
        Path.Combine(projectRoot, "sdk", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    private sealed class RecordingPackager : ILakonaProjectPackager
    {
        public LakonaPackageRequest? Request { get; private set; }

        public Exception? Error { get; init; }
        public Action? OnPack { get; set; }

        public Task<LakonaPackageResult> PackAsync(
            LakonaPackageRequest request,
            IProgress<LakonaPackageProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            OnPack?.Invoke();
            if (Error is not null)
            {
                return Task.FromException<LakonaPackageResult>(Error);
            }

            progress?.Report(new LakonaPackageProgress(
                LakonaPackageStage.Building,
                "Building package."));
            var directory = request.Kind == LakonaPackageKind.Server ? "server" : "hotfix";
            return Task.FromResult(new LakonaPackageResult(
                request.Kind,
                Path.Combine(request.ProjectRoot, "artifacts", directory, $"{directory}.zip"),
                request.RuntimeIdentifier,
                request.Configuration,
                "20260730-120000Z"));
        }
    }

    private sealed class RecordingArtifactFolderLauncher : IArtifactFolderLauncher
    {
        public Exception? Error { get; set; }
        public int Calls { get; private set; }
        public string? OpenedArtifactPath { get; private set; }

        public void OpenContainingFolder(string artifactPath)
        {
            OpenedArtifactPath = artifactPath;
            Calls++;
            if (Error is not null) throw Error;
        }
    }
}
