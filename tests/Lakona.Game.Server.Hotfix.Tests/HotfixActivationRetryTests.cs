using System.Security.Cryptography;
using System.Text.Json;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.HotfixAdmin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed partial class HotfixActivationRetryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("same-operation")]
    [InlineData("another-operation")]
    public async Task RepeatedActivationPreservesGenerationAndRollback(string? retryOperation)
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await fixture.Admin.ActivateAsync(new("v2", "v1", "same-operation"), Token);
        var retry = await fixture.Admin.ActivateAsync(new("v2", null, retryOperation), Token);
        Assert.Equal(first.DispatchTableVersion, retry.DispatchTableVersion);
        Assert.Equal("v1", retry.PreviousPointerVersion);
        Assert.Equal(1, fixture.Manager.Reloads);
        Assert.Equal(1, fixture.Manager.Validations);
        await fixture.AssertStateAsync("v2", "v1", "v2");

        await fixture.Admin.RollbackAsync(Token);
        await fixture.AssertStateAsync("v1", "v2", "v1");
        var rolledBack = fixture.Runtime.Current.DispatchTableVersion;
        await fixture.Admin.ActivateAsync(new("v1", null, null), Token);
        Assert.Equal(rolledBack, fixture.Runtime.Current.DispatchTableVersion);
        await fixture.AssertStateAsync("v1", "v2", "v1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("v0")]
    public async Task FirstVersionRepeatPreservesMissingOrExistingRollback(string? previous)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.WritePointerAsync("previous.txt", previous, Token);
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        await fixture.Admin.ActivateAsync(new("v1", null, null), Token);
        Assert.Equal(generation, fixture.Runtime.Current.DispatchTableVersion);
        Assert.Equal(0, fixture.Manager.Reloads);
        await fixture.AssertStateAsync("v1", previous, "v1");
    }

    [Fact]
    public async Task PointerAheadOfRuntimeStillLoadsTargetWithoutLosingPrevious()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.WritePointerAsync("current.txt", "v2", Token);
        await fixture.Store.WritePointerAsync("previous.txt", "v1", Token);
        await fixture.Admin.ActivateAsync(new("v2", "v2", null), Token);
        Assert.Equal(1, fixture.Manager.Validations);
        Assert.Equal(1, fixture.Manager.Reloads);
        await fixture.AssertStateAsync("v2", "v1", "v2");
        await fixture.Admin.RollbackAsync(Token);
        await fixture.AssertStateAsync("v1", "v2", "v1");
    }

    [Fact]
    public async Task RuntimeAheadOfPointerDoesNotSkipPointerRepair()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        await fixture.Store.WritePointerAsync("current.txt", "v1", Token);
        await fixture.Store.WritePointerAsync("previous.txt", "v0", Token);
        await fixture.Admin.ActivateAsync(new("v2", "v1", null), Token);
        await fixture.AssertStateAsync("v2", "v1", "v2");
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("checksum")]
    [InlineData("tag")]
    public async Task RepeatedActivationStillEnforcesPreconditionsAndPackageValidation(string failure)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        if (failure == "checksum")
            await File.AppendAllTextAsync(Path.Combine(fixture.Store.VersionDirectory("v2"), "Server.Hotfix.dll"), "tampered", Token);
        if (failure == "tag") await fixture.WriteVersionAsync("v2", "other-build");
        var exception = await Assert.ThrowsAsync<HotfixAdminException>(() =>
            fixture.Admin.ActivateAsync(new("v2", failure == "conflict" ? "v1" : null, null), Token));
        Assert.Contains(failure switch
        {
            "conflict" => "expected 'v1'",
            "checksum" => "Checksum mismatch",
            _ => "BuildTag"
        }, exception.Message);
        Assert.Equal(generation, fixture.Runtime.Current.DispatchTableVersion);
        await fixture.AssertStateAsync("v2", "v1", "v2");
    }

    [Theory]
    [InlineData("activate", "validation", false)]
    [InlineData("activate", "reload", false)]
    [InlineData("repair", "validation", false)]
    [InlineData("repair", "reload", false)]
    [InlineData("rollback", "validation", false)]
    [InlineData("rollback", "reload", false)]
    [InlineData("activate", "validation", true)]
    [InlineData("activate", "reload", true)]
    [InlineData("repair", "validation", true)]
    [InlineData("repair", "reload", true)]
    [InlineData("rollback", "validation", true)]
    [InlineData("rollback", "reload", true)]
    public async Task FailedOrCanceledOperationPreservesPointersAndRuntime(string operation, string stage, bool cancel)
    {
        await using var fixture = await Fixture.CreateAsync();
        var current = "v1";
        string? previous = null;
        var loaded = "v1";
        if (operation == "rollback")
        {
            await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
            current = loaded = "v2";
            previous = "v1";
        }
        else if (operation == "repair")
        {
            current = "v2";
            previous = "v1";
            await fixture.Store.WritePointerAsync("current.txt", current, Token);
            await fixture.Store.WritePointerAsync("previous.txt", previous, Token);
        }
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        async Task Fail(CancellationToken token)
        {
            // Observe the actual mutation boundary rather than relying on scheduling delays.
            var expectedCurrent = stage == "validation" ? current : operation == "rollback" ? "v1" : "v2";
            var expectedPrevious = stage == "validation" || operation == "repair" ? previous : current;
            var status = await fixture.Admin.GetStatusAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
            var active = Assert.IsType<HotfixAdminOperation>(status.ActiveOperation);
            Assert.Equal(operation == "rollback" ? "rollback" : "activate", active.Kind);
            Assert.Equal(stage, active.Phase);
            Assert.Equal(operation == "rollback" ? "v1" : "v2", active.TargetVersion);
            Assert.Equal(expectedCurrent, status.CurrentPointerVersion);
            Assert.Equal(expectedPrevious, status.PreviousPointerVersion);
            Assert.Equal(expectedCurrent, await fixture.Store.ReadPointerAsync("current.txt", Token));
            Assert.Equal(expectedPrevious, await fixture.Store.ReadPointerAsync("previous.txt", Token));
            if (cancel)
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
            throw new IOException("Injected before publication.");
        }
        if (stage == "validation") fixture.Manager.BeforeValidation = Fail;
        else fixture.Manager.BeforeReload = Fail;
        Task Invoke() => operation == "rollback"
            ? fixture.Admin.RollbackAsync(cancellation.Token)
            : fixture.Admin.ActivateAsync(new("v2", null, null), cancellation.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Invoke);
        else await Assert.ThrowsAsync<IOException>(Invoke);
        Assert.Equal(generation, fixture.Runtime.Current.DispatchTableVersion);
        await fixture.AssertStateAsync(current, previous, loaded);

        // The lock and previous target must remain usable after failure/cancellation.
        fixture.Manager.BeforeValidation = fixture.Manager.BeforeReload = null;
        if (operation == "rollback")
        {
            await fixture.Admin.RollbackAsync(Token);
            await fixture.AssertStateAsync("v1", "v2", "v1");
        }
        else
        {
            await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
            await fixture.AssertStateAsync("v2", "v1", "v2");
            await fixture.Admin.RollbackAsync(Token);
            await fixture.AssertStateAsync("v1", "v2", "v1");
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("warning")]
    [InlineData("cancel")]
    [InlineData("reject")]
    public async Task StatusTracksActivationWithoutWaitingForItsPublication(string outcome)
    {
        var participant = new BlockingPublicationParticipant();
        await using var fixture = await Fixture.CreateAsync(participant);
        var initial = fixture.Runtime.Current;
        var route = new HotfixAdminStatusRoute(fixture.Admin);
        var deadline = TimeSpan.FromSeconds(5);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (outcome == "warning")
            fixture.Runtime.Reloaded += (_, _) => throw new InvalidOperationException("Observer failed.");

        var entered = participant.BlockNextActivation();
        var pending = fixture.Admin.ActivateAsync(new("v2", "v1", null), cancel.Token);
        try
        {
            await entered.WaitAsync(deadline, Token);
            using var json = await ReadStatusAsync();
            var live = json.RootElement;
            var operation = live.GetProperty("activeOperation");
            Assert.Equal("activate", operation.GetProperty("kind").GetString());
            Assert.Equal("reload", operation.GetProperty("phase").GetString());
            Assert.Equal("v2", operation.GetProperty("targetVersion").GetString());
            Assert.True(operation.GetProperty("sequence").GetInt64() > 0);
            Assert.Equal("v2", live.GetProperty("currentPointerVersion").GetString());
            Assert.Equal("v1", live.GetProperty("previousPointerVersion").GetString());
            Assert.Equal("v1", live.GetProperty("loadedVersion").GetString());
            Assert.Equal(initial.DispatchTableVersion, live.GetProperty("dispatchTableVersion").GetInt64());
            Assert.Same(initial, fixture.Runtime.Current);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            if (outcome == "cancel") cancel.Cancel();
            if (outcome == "reject") participant.RejectActivation();
            else participant.ReleaseActivation();
        }

        if (outcome == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else if (outcome == "reject") await Assert.ThrowsAsync<HotfixAdminException>(() => pending);
        else Assert.Null((await pending).ActiveOperation);
        using var stable = await ReadStatusAsync();
        Assert.False(stable.RootElement.TryGetProperty("activeOperation", out _));
        var completed = await fixture.Admin.GetStatusAsync(Token);
        Assert.Equal(outcome switch
        {
            "reject" => "Failed",
            "warning" => "SucceededWithWarnings",
            _ => "Succeeded"
        }, completed.LastReloadStatus);
        Assert.Equal(outcome == "reject", completed.LastOperationFailure is not null);
        Assert.Equal(outcome == "warning", completed.LastOperationWarnings.Count > 0);
        if (outcome is "cancel" or "reject") await fixture.AssertStateAsync("v1", null, "v1");
        else await fixture.AssertStateAsync("v2", "v1", "v2");

        async Task<JsonDocument> ReadStatusAsync()
        {
            var response = await route.HandleAsync(new("GET", route.Path, Stream.Null, true), Token)
                .AsTask().WaitAsync(deadline, Token);
            Assert.Equal(200, response.StatusCode);
            return JsonDocument.Parse(response.Body);
        }
    }

    [Fact]
    public async Task FailureReplacingCurrentPointerRestoresThePreviousFileAndEndsProgress()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.WritePointerAsync("previous.txt", "v0", Token);
        var path = Path.Combine(fixture.Root, "current.txt");
        File.Move(path, path + ".saved");
        Directory.CreateDirectory(path);

        var failure = await Record.ExceptionAsync(() => fixture.Admin.ActivateAsync(new("v2", null, null), Token));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        var status = await fixture.Admin.GetStatusAsync(Token);
        Assert.Null(status.ActiveOperation);
        Assert.Equal("v0", status.PreviousPointerVersion);
        Assert.Equal("v1", status.LoadedVersion);
        Assert.Equal(0, fixture.Manager.Reloads);
    }

    [Fact]
    public async Task RejectingAnActivationRestoresPointersBeforeADirectReloadCanReadTheSource()
    {
        var participant = new BlockingPublicationParticipant();
        await using var fixture = await Fixture.CreateAsync(participant);
        var publisher = (IHotfixVersionPublisher)fixture.Runtime;
        var restoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = TimeSpan.FromSeconds(5);
        var entered = participant.BlockNextActivation();
        var transition = new HotfixVersionTransition("v2",
            token => fixture.Store.WritePointerAsync("current.txt", "v2", token),
            async _ =>
            {
                restoring.TrySetResult();
                await release.Task.WaitAsync(wait, Token);
                await fixture.Store.WritePointerAsync("current.txt", "v1", Token);
            });
        var activation = publisher.ReloadVersionAsync(transition, Token).AsTask();
        Task<HotfixReloadResult> pending;
        try
        {
            await entered.WaitAsync(wait, Token);
            participant.RejectActivation();
            await restoring.Task.WaitAsync(wait, Token);
            pending = fixture.Runtime.ReloadAsync(Token).AsTask();
            Assert.False(pending.IsCompleted);
            Assert.Equal("v2", await fixture.Store.ReadPointerAsync("current.txt", Token));
        }
        finally
        {
            participant.ReleaseActivation();
            release.TrySetResult();
        }

        Assert.Equal(HotfixReloadStatus.Failed, (await activation.WaitAsync(wait, Token)).Status);
        var result = await pending.WaitAsync(wait, Token);
        Assert.True(result.Succeeded);
        Assert.Equal("v1", result.RequestedVersion);
        await fixture.AssertStateAsync("v1", null, "v1");
    }

    [Fact]
    public async Task AChangedSourceCannotPublishADifferentVersionUnderTheApprovedTarget()
    {
        await using var fixture = await Fixture.CreateAsync();
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        var restores = 0;
        var transition = new HotfixVersionTransition("v2", _ => Task.CompletedTask,
            _ => { restores++; return Task.CompletedTask; });
        var result = await ((IHotfixVersionPublisher)fixture.Runtime).ReloadVersionAsync(transition, Token);
        Assert.False(result.Succeeded);
        Assert.Contains("resolved 'v1'", result.ErrorMessage);
        Assert.Equal(generation, fixture.Runtime.Current.DispatchTableVersion);
        Assert.Equal(1, restores);
        await fixture.AssertStateAsync("v1", null, "v1");
    }

    [Fact]
    public async Task FinalLogFailureCannotUndoActivationSameVersionReloadOrRollback()
    {
        var logger = new ThrowingHotfixLogger();
        await using var services = new ServiceCollection().AddLogging(b => b.AddProvider(logger)).BuildServiceProvider();
        await using var fixture = await Fixture.CreateWithServicesAsync(services);
        var admin = fixture.BuiltInAdmin;
        var initial = fixture.Runtime.Current.DispatchTableVersion;
        var notifications = 0;
        fixture.Runtime.Reloaded += (_, _) => notifications++;
        logger.ShouldFail = message => message.Contains("Hotfix reload succeeded", StringComparison.Ordinal);

        var activated = await admin.ActivateAsync(new("v2", "v1", null), Token);
        Assert.True(activated.DispatchTableVersion > initial);
        Assert.Equal("Succeeded", activated.LastReloadStatus);
        await fixture.AssertStateAsync("v2", "v1", "v2");
        var retry = await admin.ActivateAsync(new("v2", "v2", null), Token);
        Assert.Equal(activated.DispatchTableVersion, retry.DispatchTableVersion);
        var reloaded = await admin.ReloadAsync(Token);
        Assert.True(reloaded.DispatchTableVersion > activated.DispatchTableVersion);
        await fixture.AssertStateAsync("v2", "v1", "v2");
        Assert.Equal(2, logger.Failures);
        Assert.Equal(2, notifications);

        await admin.RollbackAsync(Token);
        Assert.Equal(3, logger.Failures);
        Assert.Equal(3, notifications);
        await fixture.AssertStateAsync("v1", "v2", "v1");
        await fixture.Runtime.DisposeAsync();
        await using var restarted = new HotfixManager(
            new VersionPointerHotfixAssemblySource(fixture.Root, "current.txt", "Server.Hotfix.dll"));
        var restored = await restarted.ReloadAsync(Token);
        Assert.True(restored.Succeeded);
        Assert.Equal("v1", restored.Current.Version);
    }

    [Fact]
    public async Task FaultAfterPublicationKeepsCommittedPointer()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Manager.AfterReload = () => throw new IOException("observer failed after publication");
        await Assert.ThrowsAsync<IOException>(() => fixture.Admin.ActivateAsync(new("v2", null, null), Token));
        await fixture.AssertStateAsync("v2", "v1", "v2");
    }

    [Theory]
    [InlineData("READY")]
    [InlineData("hotfix.json")]
    [InlineData("checksums.sha256")]
    [InlineData("missing.pdb")]
    public async Task VersionSourceChecksWholeInstallationBeforeBinding(string name)
    {
        await using var fixture = await Fixture.CreateAsync();
        var path = fixture.Store.VersionDirectory("v1");
        if (name == "missing.pdb")
            await File.AppendAllTextAsync(Path.Combine(path, "checksums.sha256"), new string('0', 64) + " missing.pdb\n", Token);
        else File.Delete(Path.Combine(path, name));
        var source = new VersionPointerHotfixAssemblySource(fixture.Root, "current.txt", "Server.Hotfix.dll");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => source.ResolveAsync(Token).AsTask());
        Assert.False((await fixture.Runtime.ReloadAsync(Token)).Succeeded);
        Assert.Equal("v1", fixture.Runtime.Current.Version);
    }

    [Fact]
    public async Task CancellationAfterPublicationKeepsNewVersionAndRetryKeepsRollback()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        fixture.Manager.AfterReload = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Admin.ActivateAsync(new("v2", null, null), cancellation.Token));
        await fixture.AssertStateAsync("v2", "v1", "v2");
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        fixture.Manager.AfterReload = null;
        await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        Assert.Equal(generation, fixture.Runtime.Current.DispatchTableVersion);
        await fixture.Admin.RollbackAsync(Token);
        await fixture.AssertStateAsync("v1", "v2", "v1");
    }

    [Fact]
    public async Task RepeatRetainsPublicationWarningsAndClearsAnEarlierAdminFailure()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Runtime.Reloaded += (_, _) => throw new InvalidOperationException("observer warning");
        var first = await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        Assert.NotEmpty(first.LastOperationWarnings);
        var repeated = await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        Assert.Equal(first.LastOperationWarnings, repeated.LastOperationWarnings);
        Assert.Equal(first.DispatchTableVersion, repeated.DispatchTableVersion);

        await Assert.ThrowsAsync<HotfixAdminException>(() =>
            fixture.Admin.ActivateAsync(new("v2", "v1", null), Token));
        Assert.NotNull((await fixture.Admin.GetStatusAsync(Token)).LastOperationFailure);
        var recovered = await fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        Assert.Null(recovered.LastOperationFailure);
        Assert.Equal(first.DispatchTableVersion, recovered.DispatchTableVersion);
        Assert.Equal(1, fixture.Manager.Reloads);
        await fixture.AssertStateAsync("v2", "v1", "v2");
    }

    [Fact]
    public async Task ConcurrentSameVersionActivationsPublishOnceAndExplicitReloadStillReloads()
    {
        await using var fixture = await Fixture.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long sequence = 0;
        fixture.Manager.BeforeReload = async token => { entered.TrySetResult(); await resume.Task.WaitAsync(token); };
        var first = fixture.Admin.ActivateAsync(new("v2", null, null), Token);
        Task<HotfixStatusResponse>? second = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            second = fixture.Admin.ActivateAsync(new("v2", null, null), Token);
            Assert.False(second.IsCompleted);
            var live = await fixture.Admin.GetStatusAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
            sequence = Assert.IsType<HotfixAdminOperation>(live.ActiveOperation).Sequence;
            Assert.Equal("activate", live.ActiveOperation.Kind);
        }
        finally
        {
            resume.TrySetResult();
            await first;
            if (second is not null) await second;
        }
        Assert.Equal(1, fixture.Manager.Reloads);
        await fixture.AssertStateAsync("v2", "v1", "v2");
        var generation = fixture.Runtime.Current.DispatchTableVersion;
        fixture.Manager.BeforeReload = async token =>
        {
            var status = await fixture.Admin.GetStatusAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
            var operation = Assert.IsType<HotfixAdminOperation>(status.ActiveOperation);
            Assert.Equal("reload", operation.Kind);
            Assert.Equal("reload", operation.Phase);
            Assert.True(operation.Sequence > sequence);
        };
        await fixture.Admin.ReloadAsync(Token);
        Assert.True(fixture.Runtime.Current.DispatchTableVersion > generation);
        await fixture.AssertStateAsync("v2", "v1", "v2");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "LakonaHotfixActivationTests", Guid.NewGuid().ToString("N"));
        public HotfixVersionStore Store { get; }
        public HotfixManager Runtime { get; }
        public ControlledManager Manager { get; }
        public HotfixAdminController Admin { get; }

        public HotfixAdminController BuiltInAdmin { get; }

        private Fixture(IServiceProvider? services, IHotfixRuntimePublicationParticipant[] participants)
        {
            Store = new(Root);
            Runtime = new(new VersionPointerHotfixAssemblySource(Root, "current.txt", "Server.Hotfix.dll"), rootServices: services, participants: participants);
            Manager = new(Runtime);
            var options = new HotfixAdminOptions { HotfixRoot = Root, BuildTag = "test" };
            Admin = new(options, Store, Manager);
            BuiltInAdmin = new(options, Store, Runtime);
        }

        public static Task<Fixture> CreateAsync(params IHotfixRuntimePublicationParticipant[] participants) =>
            CreateWithServicesAsync(null, participants);

        public static async Task<Fixture> CreateWithServicesAsync(
            IServiceProvider? services, params IHotfixRuntimePublicationParticipant[] participants)
        {
            var fixture = new Fixture(services, participants);
            try
            {
                await fixture.WriteVersionAsync("v1");
                await fixture.WriteVersionAsync("v2");
                await fixture.Store.WritePointerAsync("current.txt", "v1", Token);
                var result = await fixture.Runtime.ReloadAsync(Token);
                Assert.True(result.Succeeded, string.Join("; ", result.Diagnostics));
                return fixture;
            }
            catch { await fixture.DisposeAsync(); throw; }
        }

        public async Task WriteVersionAsync(string version, string buildTag = "test")
        {
            var directory = Store.VersionDirectory(version);
            Directory.CreateDirectory(directory);
            var compilation = CSharpCompilation.Create("ActivationTest" + Guid.NewGuid().ToString("N"),
                [CSharpSyntaxTree.ParseText($"public static class Marker {{ public static string Value() => \"{version}\"; }}")],
                HotfixTestMetadataReferences.CreateDefaultReferences(typeof(object)),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using (var dll = File.Create(Path.Combine(directory, "Server.Hotfix.dll")))
            {
                var emitted = HotfixFixtureCompiler.Generate(compilation).Emit(dll, cancellationToken: Token);
                Assert.True(emitted.Success, string.Join("; ", emitted.Diagnostics));
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "hotfix.json"), JsonSerializer.Serialize(
                new HotfixPackageManifest(version, DateTimeOffset.UtcNow, "Server.Hotfix.dll", "net10.0", buildTag, "test"),
                HotfixAdminJson.Options), Token);
            var lines = new List<string>();
            foreach (var name in new[] { "Server.Hotfix.dll", "hotfix.json" })
                lines.Add(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(directory, name), Token))) + " " + name);
            await File.WriteAllLinesAsync(Path.Combine(directory, "checksums.sha256"), lines, Token);
            await File.WriteAllTextAsync(Path.Combine(directory, "READY"), "", Token);
        }

        public async Task AssertStateAsync(string current, string? previous, string loaded)
        {
            var status = await Admin.GetStatusAsync(Token);
            Assert.Null(status.ActiveOperation);
            Assert.Equal(current, status.CurrentPointerVersion);
            Assert.Equal(previous, status.PreviousPointerVersion);
            Assert.Equal(loaded, status.LoadedVersion);
            var runtime = ((IHotfixRuntimeAccessor)Runtime).Current;
            Assert.Equal(loaded, runtime.MainAssembly!.GetType("Marker")!.GetMethod("Value")!.Invoke(null, null));
        }

        public async ValueTask DisposeAsync()
        {
            try { await Runtime.DisposeAsync(); }
            finally { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
        }
    }

    private sealed class ControlledManager(HotfixManager inner) : IHotfixManager
    {
        public bool SupportsVersionActivation(string hotfixRoot) => inner.SupportsVersionActivation(hotfixRoot);
        public int Validations { get; private set; }
        public int Reloads { get; private set; }
        public Func<CancellationToken, Task>? BeforeValidation { get; set; }
        public Func<CancellationToken, Task>? BeforeReload { get; set; }
        public Action? AfterReload { get; set; }
        public HotfixSnapshot Current => inner.Current;
        public event EventHandler<HotfixReloadResult>? Reloaded { add => inner.Reloaded += value; remove => inner.Reloaded -= value; }
        public ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default) => inner.ValidateAsync(cancellationToken);
        public async ValueTask<HotfixReloadResult> ValidateAsync(IHotfixAssemblySource source, CancellationToken cancellationToken = default)
        {
            Validations++;
            if (BeforeValidation is not null) await BeforeValidation(cancellationToken);
            return await inner.ValidateAsync(source, cancellationToken);
        }
        public async ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            Reloads++;
            if (BeforeReload is not null) await BeforeReload(cancellationToken);
            var result = await inner.ReloadAsync(cancellationToken);
            AfterReload?.Invoke();
            return result;
        }
    }
}
