using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed class HotfixCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Table_owned_modules_all_clean_up_without_masking_activation_failure(bool constructorFails)
    {
        var directory = Path.Combine(Path.GetTempPath(), "lakona-table-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        HotfixAssemblyLoadContext? context = null;
        try
        {
            Emit(directory, constructorFails, true, true, secondModule: true);
            var path = Path.Combine(directory, "Hotfix.dll");
            context = new HotfixAssemblyLoadContext(path, []);
            var scan = HotfixBehaviorScanner.Scan(context.LoadMainAssemblyFromBytes(path));
            Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
            var table = new HotfixDispatchTable(1, scan.Methods, scan.Services, scan.ActorMethods,
                scan.ActorLifecycles, scan.TimerMethods, scan.HttpEndpoints);
            var unloaded = false;
            context.Unloading += _ => unloaded = true;
            if (constructorFails)
            {
                var error = Assert.Throws<AggregateException>(() => table.ValidateModuleActivation(new EmptyProvider()));
                Assert.Contains("CONSTRUCTOR_FAILURE", error.Message);
                Assert.Contains("CLEANUP_FAILURE", error.Message);
            }
            else table.ValidateModuleActivation(new EmptyProvider());
            var provider = new FailingProvider();
            var failures = await HotfixResourceCleanup.RunAsync(table, provider, context);
            Assert.True(unloaded);
            Assert.Equal(1, provider.DisposeCalls);
            Assert.Contains(failures, failure => failure.Message.Contains("PROVIDER_FAILURE"));
            if (!constructorFails) Assert.Contains(failures, failure => failure.Message.Contains("CLEANUP_FAILURE"));
            await table.DisposeAsync();
            var disposals = await File.ReadAllLinesAsync(Path.Combine(directory, "disposals.txt"), TestContext.Current.CancellationToken);
            Assert.Equal(["BService", "AService"], disposals);
        }
        finally
        {
            context?.Unload();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Candidate_cleanup_failure_is_reported_and_later_reload_recovers(bool constructorFails, bool asyncDispose)
    {
        var directory = Path.Combine(Path.GetTempPath(), "lakona-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var observer = new CandidateObserver();
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(directory, "Hotfix.dll"), participants: [observer]);
        try
        {
            Emit(directory, false, false, false);
            var initial = await manager.ReloadAsync(TestContext.Current.CancellationToken);
            Assert.True(initial.Succeeded, initial.ErrorMessage);
            Emit(directory, constructorFails, asyncDispose, true);
            var validation = await manager.ValidateAsync(TestContext.Current.CancellationToken);
            Assert.False(validation.Succeeded);
            Assert.Contains(validation.Diagnostics, text => text.Contains("CLEANUP_FAILURE"));
            if (constructorFails) Assert.Contains("CONSTRUCTOR_FAILURE", validation.ErrorMessage);
            else Assert.True(observer.Unloaded);
            Assert.Equal(initial.Current.DispatchTableVersion, manager.Current.DispatchTableVersion);
            if (constructorFails)
            {
                var failed = await manager.ReloadAsync(TestContext.Current.CancellationToken);
                Assert.False(failed.Succeeded);
                Assert.Contains("CONSTRUCTOR_FAILURE", failed.ErrorMessage);
                Assert.Contains(failed.Diagnostics, text => text.Contains("CLEANUP_FAILURE"));
            }
            var lines = await File.ReadAllLinesAsync(Path.Combine(directory, "disposals.txt"), TestContext.Current.CancellationToken);
            Assert.Equal(constructorFails ? 2 : 1, lines.Length);
            Emit(directory, false, false, false);
            Assert.True((await manager.ReloadAsync(TestContext.Current.CancellationToken)).Succeeded);
        }
        finally
        {
            await manager.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("reject", false)]
    [InlineData("cancel", false)]
    [InlineData("success", true)]
    [InlineData("reject", true)]
    [InlineData("cancel", true)]
    [InlineData("cancel-during-drain", false)]
    public async Task Standalone_validation_protects_leases_until_the_last_user_finishes(
        string outcome, bool cleanupFails)
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var directory = Directory.CreateTempSubdirectory("lakona-validation-");
        var observer = new ValidationLeaseObserver(outcome);
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(directory.FullName, "Hotfix.dll"),
            participants: [observer]);
        var initial = manager.Current;
        var deadline = TimeSpan.FromSeconds(5);
        try
        {
            Emit(directory.FullName, false, true, cleanupFails);
            var validation = manager.ValidateAsync(cancellation.Token).AsTask();
            var (first, last) = await observer.Acquired.Task.WaitAsync(deadline, ct);
            var candidate = first.Snapshot;
            var services = candidate.Services;
            try
            {
                await WaitForClosedAdmissionAsync(candidate, ct).WaitAsync(deadline, ct);
                if (outcome == "cancel-during-drain") cancellation.Cancel();
                Assert.False(validation.IsCompleted);
                Assert.Equal(0, observer.Unloads);
                Assert.Same(initial, manager.Current);
                Assert.False(File.Exists(Path.Combine(directory.FullName, "disposals.txt")));
                first.Dispose();
                Assert.False(validation.IsCompleted);
                Assert.Same(candidate, last.Snapshot);
                Assert.NotNull(last.Services.GetService(typeof(IServiceProvider)));
                Assert.Equal(0, observer.Unloads);
            }
            finally
            {
                first.Dispose();
                last.Dispose();
            }

            if (outcome.StartsWith("cancel", StringComparison.Ordinal))
            {
                if (cleanupFails)
                {
                    var error = await Assert.ThrowsAsync<AggregateException>(() => validation.WaitAsync(deadline, ct));
                    Assert.Contains(error.InnerExceptions, e => e is OperationCanceledException);
                    Assert.Contains(error.InnerExceptions, e => e.Message.Contains("CLEANUP_FAILURE"));
                }
                else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validation.WaitAsync(deadline, ct));
            }
            else
            {
                var result = await validation.WaitAsync(deadline, ct);
                Assert.Equal(outcome == "success" && !cleanupFails, result.Succeeded);
                if (outcome == "reject") Assert.Contains("validation rejected", result.Diagnostics);
                if (cleanupFails) Assert.Contains(result.Diagnostics, text => text.Contains("CLEANUP_FAILURE"));
            }
            Assert.Same(initial, manager.Current);
            Assert.Equal(1, observer.Unloads);
            Assert.Throws<ObjectDisposedException>(() => candidate.AcquireLease());
            Assert.Throws<ObjectDisposedException>(() => services.GetService(typeof(IServiceProvider)));
            Assert.Single(await File.ReadAllLinesAsync(Path.Combine(directory.FullName, "disposals.txt"), ct));
        }
        finally
        {
            // A timeout racing the callback must also release both test leases.
            if (!observer.Acquired.TrySetCanceled(ct))
            {
                var held = await observer.Acquired.Task;
                held.Item1.Dispose();
                held.Item2.Dispose();
            }
            await manager.DisposeAsync();
            directory.Delete(recursive: true);
        }

        static async Task WaitForClosedAdmissionAsync(HotfixRuntimeSnapshot candidate, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (true)
            {
                try { candidate.AcquireLease().Dispose(); }
                catch (ObjectDisposedException) { return; }
                await Task.Delay(1, timeout.Token);
            }
        }
    }

    private sealed class ValidationLeaseObserver(string outcome) : IHotfixRuntimePublicationParticipant
    {
        internal readonly TaskCompletionSource<(HotfixRuntimeSnapshotLease, HotfixRuntimeSnapshotLease)> Acquired =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Unloads;

        public async ValueTask ValidateAsync(HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate,
            CancellationToken cancellationToken)
        {
            candidate.LoadContext!.Unloading += _ => Interlocked.Increment(ref Unloads);
            var held = await Task.Run(
                () => (candidate.AcquireLease(), candidate.AcquireLease()), cancellationToken);
            if (!Acquired.TrySetResult(held))
            {
                held.Item1.Dispose();
                held.Item2.Dispose();
            }
            if (outcome == "reject") throw new InvalidOperationException("validation rejected");
            if (outcome == "cancel") throw new OperationCanceledException(cancellationToken);
        }

        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
            HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Standalone validation cannot prepare a publication.");
    }

    [Fact]
    public async Task Cancellation_keeps_cancellation_and_cleanup_failure_and_unloads_context()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lakona-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var observer = new CandidateObserver { Cancel = true };
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(directory, "Hotfix.dll"), participants: [observer]);
        try
        {
            Emit(directory, false, true, true);
            var error = await Assert.ThrowsAsync<AggregateException>(async () => await manager.ValidateAsync(TestContext.Current.CancellationToken));
            Assert.Contains(error.InnerExceptions, exception => exception is OperationCanceledException);
            Assert.Contains(error.InnerExceptions, exception => exception.Message.Contains("CLEANUP_FAILURE"));
            Assert.True(observer.Unloaded);
            observer.Cancel = false;
            Emit(directory, false, false, false);
            Assert.True((await manager.ReloadAsync(TestContext.Current.CancellationToken)).Succeeded);
        }
        finally
        {
            await manager.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_failure_keeps_new_generation_and_is_reported(bool deferred)
    {
        var logger = new CleanupLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var root = new ServiceCollection().AddSingleton<ILoggerFactory>(loggerFactory).BuildServiceProvider();
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"), rootServices: root);
        var oldProvider = new FailingProvider();
        var old = Runtime("old", oldProvider);
        await manager.PublishCandidateAsync(old, Snapshot("old"), TestContext.Current.CancellationToken);
        var lease = deferred ? old.AcquireLease() : null;
        try
        {
            var next = Runtime("next", new EmptyProvider());
            var result = await manager.PublishCandidateAsync(next, Snapshot("next"), TestContext.Current.CancellationToken);
            Assert.Equal("next", manager.Current.Version);
            Assert.Equal(deferred ? HotfixReloadStatus.Succeeded : HotfixReloadStatus.SucceededWithWarnings, result.Status);
            if (deferred)
            {
                Assert.Equal(0, oldProvider.DisposeCalls);
                lease!.Dispose();
                await logger.FailureLogged.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            }
            else Assert.Contains(result.Diagnostics, text => text.Contains("PROVIDER_FAILURE"));
            Assert.Equal(1, oldProvider.DisposeCalls);
            Assert.Contains("old", await logger.FailureLogged.Task);
        }
        finally
        {
            lease?.Dispose();
            await manager.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirement_success_logs_unloaded_generation(bool deferred)
    {
        var logger = new CleanupLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var root = new ServiceCollection().AddSingleton<ILoggerFactory>(loggerFactory).BuildServiceProvider();
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"), rootServices: root);
        var old = Runtime("old", new EmptyProvider());
        await manager.PublishCandidateAsync(old, Snapshot("old"), TestContext.Current.CancellationToken);
        var lease = deferred ? old.AcquireLease() : null;
        try
        {
            var result = await manager.PublishCandidateAsync(
                Runtime("next", new EmptyProvider()),
                Snapshot("next"),
                TestContext.Current.CancellationToken);
            Assert.True(result.Succeeded);
            Assert.Equal(HotfixReloadStatus.Succeeded, result.Status);
            if (deferred)
            {
                lease!.Dispose();
            }

            var text = await logger.UnloadLogged.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Contains("unloaded", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("retired", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("old", text, StringComparison.Ordinal);
        }
        finally
        {
            lease?.Dispose();
            await manager.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_retirement_releases_the_old_context_without_a_third_publication(bool asyncDispose)
    {
        var directory = Directory.CreateTempSubdirectory("lakona-retire-");
        try
        {
            await using var manager = new HotfixManager(
                new CurrentDirectoryHotfixAssemblySource(directory.FullName, "Hotfix.dll"));
            var context = await PublishAndRetireAsync(manager, directory.FullName, asyncDispose);
            for (var i = 0; i < 30 && context.IsAlive; i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(context.IsAlive);
            Assert.Equal(2, manager.Current.DispatchTableVersion);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<WeakReference> PublishAndRetireAsync(HotfixManager manager, string directory, bool asyncDispose)
    {
        var token = TestContext.Current.CancellationToken;
        Emit(directory, false, asyncDispose, true);
        Assert.True((await manager.ReloadAsync(token)).Succeeded);
        using var lease = ((IHotfixRuntimeAccessor)manager).AcquireCurrent();
        var retired = lease.Snapshot.RetirementCompletion;
        var context = new WeakReference(lease.Snapshot.LoadContext!);
        Emit(directory, false, false, false);
        Assert.True((await manager.ReloadAsync(token)).Succeeded);
        Assert.False(retired.IsCompleted);
        lease.Dispose();
        Assert.Contains(await retired.WaitAsync(TimeSpan.FromSeconds(5), token),
            error => error.Message.Contains("CLEANUP_FAILURE"));
        return context;
    }

    [Fact]
    public async Task Publish_and_shutdown_do_not_retire_the_shared_unpublished_runtime()
    {
        var manager = new HotfixManager(
            new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"));
        await manager.PublishCandidateAsync(
            Runtime("published", new EmptyProvider()),
            Snapshot("published"),
            TestContext.Current.CancellationToken);

        await manager.DisposeAsync();

        // The unpublished runtime is one process-wide shared singleton. Retiring
        // it is irreversible, so publishing or shutting down must never retire
        // it or every manager that has not published yet loses its lease.
        using (HotfixPublicationState.Empty.Runtime.AcquireLease())
        {
        }
    }

    [Fact]
    public async Task Shutdown_logs_the_unloaded_generation_with_its_source_path()
    {
        var logger = new CleanupLogger();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logger));
        using var root = new ServiceCollection().AddSingleton<ILoggerFactory>(loggerFactory).BuildServiceProvider();
        var manager = new HotfixManager(
            new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"),
            rootServices: root);
        var sourcePath = Path.Combine(Path.GetTempPath(), "unused.dll");
        await manager.PublishCandidateAsync(
            Runtime("v1", new EmptyProvider()),
            Snapshot("v1", sourcePath),
            TestContext.Current.CancellationToken);

        await manager.DisposeAsync();

        // No reload precedes the dispose here, so the first unload log is the
        // shutdown phase rather than a deferred retirement from an earlier view.
        var text = await logger.UnloadLogged.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("shutdown", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("v1", text, StringComparison.Ordinal);
        Assert.Contains(sourcePath, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Shutdown_waits_for_already_retiring_async_cleanup()
    {
        var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"));
        var provider = new DeferredProvider();
        var old = Runtime("old", provider);
        await manager.PublishCandidateAsync(old, Snapshot("old"), TestContext.Current.CancellationToken);
        try
        {
            var result = await manager.PublishCandidateAsync(Runtime("next", new EmptyProvider()), Snapshot("next"), TestContext.Current.CancellationToken);
            Assert.True(result.Succeeded);
            var shutdown = manager.DisposeAsync().AsTask();
            Assert.False(shutdown.IsCompleted);
            provider.Release.SetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Contains(await old.RetirementCompletion, error => error.Message.Contains("ASYNC_CLEANUP_FAILURE"));
        }
        finally
        {
            provider.Release.TrySetResult();
            await manager.DisposeAsync();
        }
    }

    [Fact]
    public async Task All_current_shutdown_waiters_observe_the_same_provider_failure_once()
    {
        var token = TestContext.Current.CancellationToken;
        await using var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"));
        var provider = new DeferredProvider();
        var result = await manager.PublishCandidateAsync(Runtime("active", provider), Snapshot("active"), token);
        Assert.True(result.Succeeded);
        var owner = manager.DisposeAsync().AsTask();
        var follower = manager.StopAsync(token).AsTask();
        try
        {
            Assert.False(owner.IsCompleted);
            Assert.Same(owner, follower);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ReloadAsync(token).AsTask());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.ValidateAsync(token).AsTask());
        }
        finally { provider.Release.TrySetResult(); }

        var first = await Assert.ThrowsAsync<AggregateException>(() => owner.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Contains("ASYNC_CLEANUP_FAILURE", first.ToString());
        Assert.Same(first, await Assert.ThrowsAsync<AggregateException>(() => follower));
        await manager.DisposeAsync();
        Assert.Equal(1, provider.Disposals);
    }

    private sealed class DeferredProvider : IServiceProvider, IAsyncDisposable
    {
        public int Disposals;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? GetService(Type serviceType) => null;
        public async ValueTask DisposeAsync()
        {
            Disposals++;
            await Release.Task;
            throw new InvalidOperationException("ASYNC_CLEANUP_FAILURE");
        }
    }

    [Fact]
    public async Task Failed_publication_preserves_original_and_runtime_cleanup_failures()
    {
        var observer = new CandidateObserver { FailPrepare = true };
        await using var manager = new HotfixManager(new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"), participants: [observer]);
        var provider = new FailingProvider();
        var result = await manager.PublishCandidateAsync(Runtime("bad", provider), Snapshot("bad"), TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Diagnostics, text => text.Contains("PREPARE_FAILURE"));
        Assert.Contains(result.Diagnostics, text => text.Contains("PROVIDER_FAILURE"));
        Assert.Equal(1, provider.DisposeCalls);
        observer.FailPrepare = false;
        Assert.True((await manager.PublishCandidateAsync(Runtime("next", new EmptyProvider()), Snapshot("next"), TestContext.Current.CancellationToken)).Succeeded);
    }

    private static HotfixRuntimeSnapshot Runtime(string version, IServiceProvider provider) =>
        new(new HotfixServiceInvoker(), provider, null, provider, null, null, version, null, true, null);

    private static HotfixSnapshot Snapshot(string version, string? sourcePath = null) =>
        new(version, sourcePath, DateTimeOffset.UtcNow, 1, [], null, null, null);

    private sealed class EmptyProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class FailingProvider : IServiceProvider, IDisposable
    {
        public int DisposeCalls;
        public object? GetService(Type serviceType) => null;
        public void Dispose() { DisposeCalls++; throw new ArgumentException("PROVIDER_FAILURE"); }
    }

    private sealed class CleanupLogger : ILogger<HotfixManager>, ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public TaskCompletionSource<string> FailureLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> UnloadLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            if (text.Contains("PROVIDER_FAILURE")) FailureLogged.TrySetResult(text);
            if (logLevel == LogLevel.Information && text.Contains("unloaded", StringComparison.OrdinalIgnoreCase))
                UnloadLogged.TrySetResult(text);
        }
    }

    private sealed class CandidateObserver : IHotfixRuntimePublicationParticipant
    {
        public bool Unloaded;
        public bool Cancel;
        public bool FailPrepare;
        public ValueTask ValidateAsync(HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken = default)
        {
            // Synthetic publication candidates have a service provider but no assembly load context.
            if (candidate.LoadContext is { } context) context.Unloading += _ => Unloaded = true;
            if (Cancel) throw new OperationCanceledException(cancellationToken);
            return default;
        }
        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken = default)
        {
            if (FailPrepare) throw new InvalidOperationException("PREPARE_FAILURE");
            return new(NoopHotfixRuntimePublicationTransaction.Instance);
        }
    }

    private static void Emit(string directory, bool constructorFails, bool asyncDispose, bool cleanupFails, bool secondModule = false)
    {
        var path = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(Path.Combine(directory, "disposals.txt"), true);
        var cleanup = $"File.AppendAllText({path}, GetType().Name + \"\\n\");";
        if (cleanupFails)
            cleanup += $" throw new {(asyncDispose ? "ArgumentException" : "InvalidOperationException")}(\"CLEANUP_FAILURE\");";
        var dispose = asyncDispose ? $"public async ValueTask DisposeAsync() {{ await Task.Yield(); {cleanup} }}" : $"public void Dispose() {{ {cleanup} }}";
        var source = $$"""
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using Lakona.Game.Server.Http;
            [LakonaHttpService("a")] public sealed class AService : {{(asyncDispose ? "IAsyncDisposable" : "IDisposable")}}
            {
                {{dispose}}
                [LakonaHttpEndpoint("GET", "/a")] public ValueTask<LakonaHttpResponse> Get(LakonaHttpCall call) => default;
            }
            [LakonaHttpService("z")] public sealed class ZService
            {
                public ZService() { {{(constructorFails ? "throw new InvalidOperationException(\"CONSTRUCTOR_FAILURE\");" : "")}} }
                [LakonaHttpEndpoint("GET", "/z")] public ValueTask<LakonaHttpResponse> Get(LakonaHttpCall call) => default;
            }
            """;
        if (secondModule)
            source += $$"""
                [LakonaHttpService("b")] public sealed class BService : {{(asyncDispose ? "IAsyncDisposable" : "IDisposable")}}
                {
                    {{dispose}}
                    [LakonaHttpEndpoint("GET", "/b")] public ValueTask<LakonaHttpResponse> Get(LakonaHttpCall call) => default;
                }
                """;
        var compilation = CSharpCompilation.Create("CleanupHotfix", [CSharpSyntaxTree.ParseText(source)],
            HotfixTestMetadataReferences.CreateDefaultReferences(typeof(HotfixManager), typeof(IServiceCollection)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = HotfixFixtureCompiler.Generate(compilation).Emit(Path.Combine(directory, "Hotfix.dll"));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }
}
