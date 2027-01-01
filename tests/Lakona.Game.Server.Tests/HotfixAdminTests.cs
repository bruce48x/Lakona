using System.Text.Json;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.HotfixAdmin;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.LocalAdmin;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed class HotfixAdminTests
{
    [Theory]
    [InlineData("activate")]
    [InlineData("reload")]
    public async Task Successful_operation_preserves_dependency_coverage_warnings_in_response_and_status(string operation)
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("next", HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var manager = new RecordingHotfixManager(HotfixReloadStatus.SucceededWithWarnings, "next",
            HotfixReloadStatus.SucceededWithWarnings, warnings: ["coverage incomplete: factory dependency"]);
        var admin = fixture.CreateAdmin(manager);
        ILakonaLocalAdminRoute route = operation == "activate" ? new HotfixAdminActivateRoute(admin) : new HotfixAdminReloadRoute(admin);
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"version":"next"}"""));
        var response = await route.HandleAsync(new LakonaLocalAdminRequest("POST", $"/_lakona/hotfix/{operation}", body, true),
            TestContext.Current.CancellationToken);
        Assert.Equal(200, response.StatusCode);
        using var document = JsonDocument.Parse(response.Body);
        Assert.Equal("coverage incomplete: factory dependency",
            Assert.Single(document.RootElement.GetProperty("lastOperationWarnings").EnumerateArray()).GetString());
        var status = await admin.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.Null(status.LastOperationFailure);
        Assert.Equal("coverage incomplete: factory dependency", Assert.Single(status.LastOperationWarnings));
    }

    [Theory]
    [InlineData("tag", "HOTFIX_BUILD_TAG_MISMATCH")]
    [InlineData("checksum", "HOTFIX_PACKAGE_INVALID")]
    [InlineData("missing", "HOTFIX_PACKAGE_INVALID")]
    [InlineData("conflict", "HOTFIX_CURRENT_VERSION_CHANGED")]
    public async Task Package_and_precondition_failures_reach_client_and_correlated_log(string scenario, string code)
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        if (scenario != "missing")
            await fixture.WriteVersionAsync("next", scenario == "tag" ? "wrong-tag" : HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        if (scenario == "checksum")
            await File.WriteAllTextAsync(Path.Combine(fixture.Root, "versions", "next", "Server.Hotfix.dll"), "tampered", TestContext.Current.CancellationToken);
        var logger = new AdminLogger();
        var admin = new HotfixAdminController(new HotfixAdminOptions { BuildTag = HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly) },
            fixture.Store, new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"), logger);
        var route = new HotfixAdminActivateRoute(admin);
        using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
            new HotfixActivateRequest("next", scenario == "conflict" ? "stale" : null, null), HotfixAdminJson.Options));
        var response = await route.HandleAsync(new LakonaLocalAdminRequest("POST", "/_lakona/hotfix/activate", body, true),
            TestContext.Current.CancellationToken);
        Assert.Equal(400, response.StatusCode);
        using var json = JsonDocument.Parse(response.Body);
        var diagnostic = json.RootElement.GetProperty("diagnostic");
        Assert.Equal(code, diagnostic.GetProperty("code").GetString());
        Assert.Equal("next", diagnostic.GetProperty("candidateVersion").GetString());
        Assert.Contains(diagnostic.GetProperty("correlationId").GetString()!, Assert.Single(logger.Messages));
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
    }

    private sealed class AdminLogger : ILogger<HotfixAdminController>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Theory]
    [InlineData("activate", "validation")]
    [InlineData("activate", "reload")]
    [InlineData("reload", "reload")]
    [InlineData("rollback", "validation")]
    public async Task Expected_failure_reaches_route_and_status_with_loaded_generation(string operation, string stage)
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "next", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(
            stage == "reload" ? HotfixReloadStatus.Failed : HotfixReloadStatus.Succeeded,
            "old", stage == "validation" ? HotfixReloadStatus.Failed : HotfixReloadStatus.Succeeded));
        ILakonaLocalAdminRoute route = operation switch
        {
            "activate" => new HotfixAdminActivateRoute(admin),
            "reload" => new HotfixAdminReloadRoute(admin),
            _ => new HotfixAdminRollbackRoute(admin)
        };
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"version":"next"}"""));
        var response = await route.HandleAsync(new LakonaLocalAdminRequest("POST", $"/_lakona/hotfix/{operation}", body, true),
            TestContext.Current.CancellationToken);

        Assert.Equal(400, response.StatusCode);
        using var document = JsonDocument.Parse(response.Body);
        var diagnostic = document.RootElement.GetProperty("diagnostic");
        Assert.Equal(stage, diagnostic.GetProperty("stage").GetString());
        Assert.Contains(stage + " failed", diagnostic.GetProperty("message").GetString());
        Assert.Equal("old", diagnostic.GetProperty("loadedVersion").GetString());
        Assert.Equal(7, diagnostic.GetProperty("dispatchTableVersion").GetInt64());
        Assert.NotEmpty(diagnostic.GetProperty("remediation").GetString()!);
        Assert.NotEmpty(diagnostic.GetProperty("diagnostics").EnumerateArray());
        if (operation != "reload") Assert.Equal("next", diagnostic.GetProperty("candidateVersion").GetString());
        var status = await admin.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal(diagnostic.GetProperty("correlationId").GetString(), status.LastOperationFailure?.CorrelationId);
        Assert.Equal("old", status.LoadedVersion);
        Assert.Equal("old", status.CurrentPointerVersion);
        Assert.Equal("next", status.PreviousPointerVersion);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    public async Task Invalid_request_has_actionable_diagnostic(string json)
    {
        using var fixture = HotfixAdminFixture.Create();
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"));
        var route = new HotfixAdminActivateRoute(admin);
        using var body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var response = await route.HandleAsync(new LakonaLocalAdminRequest("POST", "/_lakona/hotfix/activate", body, true),
            TestContext.Current.CancellationToken);
        Assert.Equal(400, response.StatusCode);
        Assert.Contains("HOTFIX_INVALID_REQUEST", response.Body);
        Assert.Contains("version field", response.Body);
    }

    [Fact]
    public async Task Unexpected_exception_and_cancellation_propagate_to_http_host()
    {
        using var fixture = HotfixAdminFixture.Create();
        foreach (var exception in new Exception[] { new InvalidOperationException("private-secret"), new OperationCanceledException() })
        {
            var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old", reloadException: exception));
            var route = new HotfixAdminReloadRoute(admin);
            var request = new LakonaLocalAdminRequest("POST", "/_lakona/hotfix/reload", Stream.Null, true);
            var observed = await Record.ExceptionAsync(async () =>
                await route.HandleAsync(request, TestContext.Current.CancellationToken));
            Assert.Same(exception, observed);
        }
    }

    [Fact]
    public async Task Successful_operation_clears_prior_failure()
    {
        using var fixture = HotfixAdminFixture.Create();
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"));
        await Assert.ThrowsAsync<HotfixAdminException>(() => admin.RollbackAsync(TestContext.Current.CancellationToken));
        Assert.NotNull((await admin.GetStatusAsync(TestContext.Current.CancellationToken)).LastOperationFailure);
        var status = await admin.ReloadAsync(TestContext.Current.CancellationToken);
        Assert.Null(status.LastOperationFailure);
    }

    [Fact]
    public void Default_debug_watcher_off_uses_version_pointer_source_even_when_local_admin_is_disabled()
    {
        var source = LakonaGameServerBootstrapper.CreateDefaultHotfixAssemblySourceForTesting(
            AppContext.BaseDirectory,
            new HotfixAdminOptions());

        Assert.IsType<VersionPointerHotfixAssemblySource>(source);
    }

    [Fact]
    public void Deployment_rejects_a_late_development_override_before_loading_a_loose_dll()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "lakona-server.json"), "{}");
            var error = Assert.Throws<InvalidOperationException>(() =>
                LakonaGameServerBootstrapper.CreateDefaultHotfixAssemblySourceForTesting(
                    root.FullName, new HotfixAdminOptions { DebugWatcher = "on" }));
            Assert.Contains("Lakona:Hotfix:DebugWatcher", error.Message);
            Assert.Contains("current.txt", error.Message);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Debug_watcher_on_uses_current_directory_source()
    {
        var source = LakonaGameServerBootstrapper.CreateDefaultHotfixAssemblySourceForTesting(
            AppContext.BaseDirectory,
            new HotfixAdminOptions
            {
                DebugWatcher = "On"
            });

        Assert.IsType<CurrentDirectoryHotfixAssemblySource>(source);
    }

    [Fact]
    public async Task Directory_source_cannot_activate_or_rollback_even_when_configuration_says_off()
    {
        using var fixture = HotfixAdminFixture.Create();
        var token = TestContext.Current.CancellationToken;
        await fixture.Store.WritePointerAsync("current.txt", "old", token);
        await fixture.Store.WritePointerAsync("previous.txt", "before", token);
        await using var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(fixture.Root, "dummy.dll"));
        var admin = new HotfixAdminController(new HotfixAdminOptions(), fixture.Store, manager);
        var activate = await Assert.ThrowsAsync<HotfixAdminException>(() => admin.ActivateAsync(new("next", null, null), token));
        var rollback = await Assert.ThrowsAsync<HotfixAdminException>(() => admin.RollbackAsync(token));
        Assert.Equal("HOTFIX_VERSION_SOURCE_REQUIRED", activate.Diagnostic.Code);
        Assert.Equal(activate.Diagnostic.Code, rollback.Diagnostic.Code);
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", token));
        Assert.Equal("before", await fixture.Store.ReadPointerAsync("previous.txt", token));
        Assert.Equal(0, manager.Current.DispatchTableVersion);
    }

    [Fact]
    public async Task Status_returns_current_pointer_and_loaded_version()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "v20260612-153045Z", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "v20260612-145812Z", TestContext.Current.CancellationToken);
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "loaded-v1"));

        var status = await admin.GetStatusAsync(TestContext.Current.CancellationToken);

        Assert.Equal("v20260612-153045Z", status.CurrentPointerVersion);
        Assert.Equal("v20260612-145812Z", status.PreviousPointerVersion);
        Assert.Equal("loaded-v1", status.LoadedVersion);
        Assert.Equal(HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly), status.BuildTag);
    }

    [Fact]
    public async Task Activate_rejects_build_tag_mismatch()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("v20260612-153045Z", buildTag: "different");
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"));

        var exception = await Assert.ThrowsAsync<HotfixAdminException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("v20260612-153045Z", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Contains("BuildTag", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Activate_rejects_checksum_mismatch()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("v20260612-153045Z", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var versionDirectory = Path.Combine(fixture.Root, "versions", "v20260612-153045Z");
        await File.WriteAllTextAsync(Path.Combine(versionDirectory, "Server.Hotfix.dll"), "changed", TestContext.Current.CancellationToken);
        var manifestHash = await Sha256Async(Path.Combine(versionDirectory, "hotfix.json"));
        await File.WriteAllLinesAsync(
            Path.Combine(versionDirectory, "checksums.sha256"),
            [$"{manifestHash} hotfix.json", "000000 Server.Hotfix.dll"],
            TestContext.Current.CancellationToken);
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"));

        var exception = await Assert.ThrowsAsync<HotfixAdminException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("v20260612-153045Z", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Contains("Checksum mismatch", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_activation_restores_current_pointer()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Failed, "old"));

        var exception = await Assert.ThrowsAsync<HotfixAdminException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("next", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Contains("reload failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("older", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Failed_dry_load_restores_current_pointer_without_advancing_previous()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(
            HotfixReloadStatus.Succeeded,
            "old",
            HotfixReloadStatus.Failed));

        var exception = await Assert.ThrowsAsync<HotfixAdminException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("next", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Contains("validation failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("older", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Dry_load_failure_does_not_mutate_pointers()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var manager = new RecordingHotfixManager(
            HotfixReloadStatus.Succeeded,
            "old",
            HotfixReloadStatus.Failed);
        var admin = fixture.CreateAdmin(manager);

        await Assert.ThrowsAsync<HotfixAdminException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("next", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("older", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
        Assert.Equal(Path.Combine(fixture.Root, "versions", "next", "Server.Hotfix.dll"), manager.ValidatedAssemblyPath);
    }

    [Fact]
    public async Task Dry_load_cancellation_does_not_mutate_pointers()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(
            HotfixReloadStatus.Succeeded,
            "old",
            validateException: new OperationCanceledException()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("next", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("older", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reload_exception_after_pointer_mutation_restores_both_pointers()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(
            HotfixReloadStatus.Succeeded,
            "old",
            reloadException: new InvalidOperationException("reload exploded")));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await admin.ActivateAsync(
                new HotfixActivateRequest("next", null, "op"),
                TestContext.Current.CancellationToken));

        Assert.Contains("reload exploded", exception.Message, StringComparison.Ordinal);
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("older", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Successful_activation_updates_previous_and_current_pointers()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.Store.WritePointerAsync("current.txt", "old", TestContext.Current.CancellationToken);
        await fixture.Store.WritePointerAsync("previous.txt", "older", TestContext.Current.CancellationToken);
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var admin = fixture.CreateAdmin(new RecordingHotfixManager(HotfixReloadStatus.Succeeded, "old"));

        await admin.ActivateAsync(
            new HotfixActivateRequest("next", null, "op"),
            TestContext.Current.CancellationToken);

        Assert.Equal("next", await fixture.Store.ReadPointerAsync("current.txt", TestContext.Current.CancellationToken));
        Assert.Equal("old", await fixture.Store.ReadPointerAsync("previous.txt", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ValidateChecksums_rejects_empty_checksum_file()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "versions", "next", "checksums.sha256"),
            "",
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await fixture.Store.ValidateChecksumsAsync("next", TestContext.Current.CancellationToken));

        Assert.Contains("empty", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateChecksums_rejects_missing_manifest_assembly_entry()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        await fixture.WriteChecksumsAsync("next", ["hotfix.json"]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await fixture.Store.ValidateChecksumsAsync("next", TestContext.Current.CancellationToken));

        Assert.Contains("Server.Hotfix.dll", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("aabbcc ..\\outside.dll")]
    [InlineData("aabbcc ../outside.dll")]
    public async Task ValidateChecksums_rejects_paths_outside_version_directory(string line)
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, "versions", "next", "checksums.sha256"),
            line,
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await fixture.Store.ValidateChecksumsAsync("next", TestContext.Current.CancellationToken));

        Assert.Contains("path", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateChecksums_rejects_duplicate_entries()
    {
        using var fixture = HotfixAdminFixture.Create();
        await fixture.WriteVersionAsync("next", buildTag: HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly));
        var versionDirectory = Path.Combine(fixture.Root, "versions", "next");
        var hash = await Sha256Async(Path.Combine(versionDirectory, "Server.Hotfix.dll"));
        await File.WriteAllLinesAsync(
            Path.Combine(versionDirectory, "checksums.sha256"),
            [$"{hash} Server.Hotfix.dll", $"{hash} Server.Hotfix.dll"],
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await fixture.Store.ValidateChecksumsAsync("next", TestContext.Current.CancellationToken));

        Assert.Contains("Duplicate", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class HotfixAdminFixture : IDisposable
    {
        private HotfixAdminFixture(string root)
        {
            Root = root;
            Store = new HotfixVersionStore(root);
        }

        public string Root { get; }

        public HotfixVersionStore Store { get; }

        public static HotfixAdminFixture Create()
        {
            var root = Path.Combine(Path.GetTempPath(), "LakonaHotfixAdminTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return new HotfixAdminFixture(root);
        }

        public HotfixAdminController CreateAdmin(IHotfixManager manager)
        {
            return new HotfixAdminController(
                new HotfixAdminOptions { HotfixRoot = Root, BuildTag = HotfixBuildTag.Get(typeof(HotfixAdminTests).Assembly) },
                Store,
                manager);
        }

        public async Task WriteVersionAsync(string version, string buildTag)
        {
            var versionDirectory = Path.Combine(Root, "versions", version);
            Directory.CreateDirectory(versionDirectory);
            var manifest = new HotfixPackageManifest(version, DateTimeOffset.UtcNow, "Server.Hotfix.dll", "net10.0", buildTag, "test");
            await File.WriteAllTextAsync(
                Path.Combine(versionDirectory, "hotfix.json"),
                JsonSerializer.Serialize(manifest, HotfixAdminJson.Options),
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(versionDirectory, "Server.Hotfix.dll"), "dll", TestContext.Current.CancellationToken);
            await WriteChecksumsAsync(version, ["Server.Hotfix.dll", "hotfix.json"]);
            await File.WriteAllTextAsync(Path.Combine(versionDirectory, "READY"), "", TestContext.Current.CancellationToken);
        }

        public async Task WriteChecksumsAsync(string version, IReadOnlyList<string> names)
        {
            var versionDirectory = Path.Combine(Root, "versions", version);
            var lines = new List<string>();
            foreach (var name in names)
            {
                var hash = await Sha256Async(Path.Combine(versionDirectory, name));
                lines.Add($"{hash} {name}");
            }

            await File.WriteAllLinesAsync(
                Path.Combine(versionDirectory, "checksums.sha256"),
                lines,
                TestContext.Current.CancellationToken);
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class RecordingHotfixManager : IHotfixManager
    {
        public bool SupportsVersionActivation(string hotfixRoot) => true;

        private readonly HotfixReloadStatus _reloadStatus;
        private readonly HotfixReloadStatus _validateStatus;
        private readonly Exception? _validateException;
        private readonly Exception? _reloadException;
        private readonly IReadOnlyList<string> _warnings;

        public RecordingHotfixManager(
            HotfixReloadStatus reloadStatus,
            string? loadedVersion,
            HotfixReloadStatus? validateStatus = null,
            Exception? validateException = null,
            Exception? reloadException = null,
            IReadOnlyList<string>? warnings = null)
        {
            _reloadStatus = reloadStatus;
            _validateStatus = validateStatus ?? HotfixReloadStatus.Succeeded;
            _validateException = validateException;
            _reloadException = reloadException;
            _warnings = warnings ?? [];
            Current = Snapshot(loadedVersion, reloadStatus);
        }

        public HotfixSnapshot Current { get; private set; }

        public event EventHandler<HotfixReloadResult>? Reloaded
        {
            add { }
            remove { }
        }

        public string? ValidatedAssemblyPath { get; private set; }

        public ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default)
        {
            if (_validateException is not null)
            {
                return ValueTask.FromException<HotfixReloadResult>(_validateException);
            }

            var result = new HotfixReloadResult(
                _validateStatus,
                Current,
                Current.Version,
                null,
                _validateStatus == HotfixReloadStatus.Failed ? ["validation failed"] : _warnings,
                _validateStatus == HotfixReloadStatus.Failed ? "validation failed" : null);
            return new ValueTask<HotfixReloadResult>(result);
        }

        public async ValueTask<HotfixReloadResult> ValidateAsync(
            IHotfixAssemblySource source,
            CancellationToken cancellationToken = default)
        {
            var resolved = await source.ResolveAsync(cancellationToken);
            ValidatedAssemblyPath = resolved.AssemblyPath;
            return await ValidateAsync(cancellationToken);
        }

        public ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            if (_reloadException is not null)
            {
                return ValueTask.FromException<HotfixReloadResult>(_reloadException);
            }

            Current = Snapshot(Current.Version, _reloadStatus);
            var result = new HotfixReloadResult(
                _reloadStatus,
                Current,
                Current.Version,
                null,
                _reloadStatus == HotfixReloadStatus.Failed ? ["reload failed"] : _warnings,
                _reloadStatus == HotfixReloadStatus.Failed ? "reload failed" : null);
            return new ValueTask<HotfixReloadResult>(result);
        }

        private static HotfixSnapshot Snapshot(string? version, HotfixReloadStatus status)
        {
            return new HotfixSnapshot(version, null, DateTimeOffset.UtcNow, 7, [], status, null, null);
        }
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, TestContext.Current.CancellationToken)).ToLowerInvariant();
    }
}
