using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed class HotfixFileWatcherTests
{
    [Fact]
    public void Options_use_plan_defaults()
    {
        var options = new HotfixFileWatcherOptions();

        Assert.Equal("hotfix", options.Directory);
        Assert.Equal("reload.signal", options.Filter);
        Assert.Equal(TimeSpan.FromSeconds(1), options.Debounce);
    }

    [Fact]
    public void AddLakonaGameHotfixFileWatcher_applies_configured_options()
    {
        var services = new ServiceCollection();
        services.AddLakonaGameHotfix(new FixedAssemblySource(typeof(HotfixFileWatcherTests).Assembly.Location));

        services.AddLakonaGameHotfixFileWatcher(options =>
        {
            options.Directory = "custom/hotfix";
            options.Filter = "Game.*.dll";
            options.Debounce = TimeSpan.FromMilliseconds(250);
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HotfixFileWatcherOptions>>().Value;
        Assert.Equal("custom/hotfix", options.Directory);
        Assert.Equal("Game.*.dll", options.Filter);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.Debounce);
    }

    [Fact]
    public void AddLakonaGameHotfixFileWatcher_registers_hosted_service()
    {
        var services = new ServiceCollection();
        services.AddLakonaGameHotfix(new FixedAssemblySource(typeof(HotfixFileWatcherTests).Assembly.Location));
        services.AddSingleton<ILogger<HotfixFileWatcherHostedService>>(NullLogger<HotfixFileWatcherHostedService>.Instance);

        services.AddLakonaGameHotfixFileWatcher();

        using var provider = services.BuildServiceProvider();
        var hostedService = Assert.Single(provider.GetServices<IHostedService>());
        Assert.IsType<HotfixFileWatcherHostedService>(hostedService);
    }

    [Fact]
    public async Task Hosted_service_reloads_after_reload_signal_change()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manager = new RecordingHotfixManager(SuccessResult());
            using var service = CreateService(directory, manager, new RecordingLogger<HotfixFileWatcherHostedService>());

            await service.StartAsync(TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Game.Hotfix.dll"),
                "fake build output",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "reload.signal"),
                "changed",
                TestContext.Current.CancellationToken);

            Assert.True(await manager.WaitForReloadAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_broken_warning_sink_does_not_end_the_watcher(bool throwOnReload)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = CreateTemporaryDirectory();
        var observed = System.Threading.Channels.Channel.CreateUnbounded<string>();
        var logger = new ThrowingHotfixLogger
        {
            ShouldFail = message => { observed.Writer.TryWrite(message); return true; }
        };
        using var factory = LoggerFactory.Create(b => b.AddProvider(logger));
        try
        {
            var manager = new RecordingHotfixManager(FailedResult()) { ThrowOnReload = throwOnReload };
            await using var service = CreateService(directory, manager, factory.CreateLogger<HotfixFileWatcherHostedService>());
            await service.StartAsync(ct);
            foreach (var signal in new[] { "one", "two" })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "reload.signal"), signal, ct);
                var message = await observed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.StartsWith(throwOnReload ? "Hotfix file-watch reload threw" : "Hotfix file-watch reload failed", message);
            }
            await service.StopAsync(ct);
            Assert.True(logger.Failures >= 2);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Hosted_service_logs_warning_when_reload_fails()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manager = new RecordingHotfixManager(FailedResult());
            var logger = new RecordingLogger<HotfixFileWatcherHostedService>();
            using var service = CreateService(directory, manager, logger);

            await service.StartAsync(TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "reload.signal"),
                "changed",
                TestContext.Current.CancellationToken);

            Assert.True(await manager.WaitForReloadAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(await logger.WaitForWarningAsync(
                "Hotfix file-watch reload failed",
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_reload_only_rechecks_the_latest_payload(bool changed)
    {
        var directory = CreateTemporaryDirectory();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var file = Path.Combine(directory, "Server.Hotfix.dll");
            var signal = Path.Combine(directory, "reload.signal");
            File.WriteAllText(file, "first");
            var manager = new BlockingHotfixManager();
            await using var service = CreateService(directory, manager, NullLogger<HotfixFileWatcherHostedService>.Instance);
            await service.StartAsync(token);
            File.WriteAllText(signal, "build");
            await manager.ReloadStarted.WaitAsync(TimeSpan.FromSeconds(5), token);
            try
            {
                for (var n = 0; n < 4; n++)
                {
                    if (changed) File.WriteAllText(file, $"version {n}");
                    File.WriteAllText(signal, $"build {n}");
                    await Task.Delay(100, token);
                }
                Assert.Equal(1, manager.Attempts);
            }
            finally { manager.ReleaseReload(); }
            if (changed) await manager.SecondReload.WaitAsync(TimeSpan.FromSeconds(5), token);
            await Task.Delay(250, token);
            await service.StopAsync(token);
            Assert.Equal(changed ? 2 : 1, manager.Attempts);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task StopAsync_waits_for_an_in_progress_reload()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var manager = new BlockingHotfixManager();
            using var service = CreateService(
                directory,
                manager,
                NullLogger<HotfixFileWatcherHostedService>.Instance);

            await service.StartAsync(TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "reload.signal"),
                "changed",
                TestContext.Current.CancellationToken);
            Task stop;
            try
            {
                await manager.ReloadStarted.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                stop = service.StopAsync(TestContext.Current.CancellationToken);
                Assert.False(stop.IsCompleted);
                Assert.Throws<InvalidOperationException>(() => { _ = service.StartAsync(TestContext.Current.CancellationToken); });
                using var canceled = new CancellationTokenSource();
                canceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StopAsync(canceled.Token));
            }
            finally { manager.ReleaseReload(); }
            await stop;
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Disposal_joins_the_real_reload_after_canceled_wait_or_callback_failure(
        bool synchronous, bool throwOnCancel)
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var directory = CreateTemporaryDirectory();
        var source = new HeldSource(throwOnCancel);
        await using var manager = new HotfixManager(source);
        var service = CreateService(directory, manager, NullLogger<HotfixFileWatcherHostedService>.Instance);
        try
        {
            Task owner, follower;
            try
            {
                await service.StartAsync(ct);
                await File.WriteAllTextAsync(Path.Combine(directory, "reload.signal"), "first", ct);
                await source.Entered.Task.WaitAsync(timeout, ct);
                if (synchronous)
                    owner = Task.Run(service.Dispose, ct);
                else
                {
                    using var canceled = new CancellationTokenSource();
                    canceled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.StopAsync(canceled.Token));
                    owner = service.StopAsync(CancellationToken.None);
                }

                await source.Canceled.Task.WaitAsync(timeout, ct);
                follower = service.DisposeAsync().AsTask();
                Assert.False(source.Exited.Task.IsCompleted);
                Assert.False(owner.IsCompleted);
                Assert.False(follower.IsCompleted);
                Assert.Throws<ObjectDisposedException>(() => { _ = service.StartAsync(ct); });
                await File.WriteAllTextAsync(Path.Combine(directory, "reload.signal"), "late", ct);
            }
            finally { source.Release.TrySetResult(); }

            foreach (var task in new[] { owner, follower })
            {
                if (throwOnCancel)
                {
                    var error = await Assert.ThrowsAsync<AggregateException>(() => task.WaitAsync(timeout, ct));
                    Assert.Contains("watch cancellation failed", error.ToString());
                }
                else await task.WaitAsync(timeout, ct);
            }
            Assert.True(source.Exited.Task.IsCompletedSuccessfully);
            Assert.Equal(1, source.Calls);
        }
        finally
        {
            try { await service.DisposeAsync(); }
            catch (AggregateException) when (throwOnCancel) { }
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Restart_uses_only_new_signals_and_a_fresh_cancellation_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var directory = CreateTemporaryDirectory();
        var manager = new BlockingHotfixManager();
        try
        {
            await using var service = CreateService(directory, manager, NullLogger<HotfixFileWatcherHostedService>.Instance);
            var signal = Path.Combine(directory, "reload.signal");
            Task stopping;
            try
            {
                await service.StartAsync(ct);
                await File.WriteAllTextAsync(signal, "first", ct);
                await manager.ReloadStarted.WaitAsync(timeout, ct);
                await File.WriteAllTextAsync(signal, "queued", ct);
                stopping = service.StopAsync(ct);
                Assert.Throws<InvalidOperationException>(() => { _ = service.StartAsync(ct); });
                await File.WriteAllTextAsync(signal, "late", ct);
            }
            finally { manager.ReleaseReload(); }
            await stopping.WaitAsync(timeout, ct);
            Assert.Equal(1, manager.Attempts);
            await service.StartAsync(ct);
            await File.WriteAllTextAsync(signal, "fresh", ct);
            await manager.SecondReload.WaitAsync(timeout, ct);
            await service.StopAsync(ct);
            Assert.Equal(2, manager.Attempts);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class HeldSource(bool throwOnCancel) : IHotfixAssemblySource
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public async ValueTask<HotfixAssemblySourceResult> ResolveAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            using var registration = cancellationToken.Register(() =>
            {
                Canceled.TrySetResult();
                if (throwOnCancel) throw new InvalidOperationException("watch cancellation failed");
            });
            Entered.TrySetResult();
            try
            {
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Source was released before cancellation.");
            }
            finally { Exited.TrySetResult(); }
        }
    }

    private static HotfixFileWatcherHostedService CreateService(
        string directory,
        IHotfixManager manager,
        ILogger<HotfixFileWatcherHostedService> logger)
    {
        return new HotfixFileWatcherHostedService(
            manager,
            Options.Create(new HotfixFileWatcherOptions
            {
                Directory = directory,
                Filter = "reload.signal",
                Debounce = TimeSpan.FromMilliseconds(50)
            }),
            logger);
    }

    private static string CreateTemporaryDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Lakona.Game.HotfixFileWatcherTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static HotfixReloadResult SuccessResult()
    {
        return new HotfixReloadResult(
            HotfixReloadStatus.Succeeded,
            EmptySnapshot(),
            "test",
            null,
            Array.Empty<string>());
    }

    private static HotfixReloadResult FailedResult()
    {
        return new HotfixReloadResult(
            HotfixReloadStatus.Failed,
            EmptySnapshot(),
            "test",
            null,
            ["load failed"],
            "load failed");
    }

    private static HotfixSnapshot EmptySnapshot()
    {
        return new HotfixSnapshot(
            null,
            null,
            null,
            0,
            Array.Empty<HotfixMethodKey>(),
            null,
            null,
            null);
    }

    private sealed class FixedAssemblySource : IHotfixAssemblySource
    {
        private readonly string _path;

        public FixedAssemblySource(string path)
        {
            _path = path;
        }

        public ValueTask<HotfixAssemblySourceResult> ResolveAsync(CancellationToken cancellationToken = default)
        {
            return new ValueTask<HotfixAssemblySourceResult>(new HotfixAssemblySourceResult(
                "test",
                _path,
                Path.GetDirectoryName(_path)!));
        }
    }

    private sealed class RecordingHotfixManager : IHotfixManager
    {
        private readonly TaskCompletionSource _reloadCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HotfixReloadResult _result;
        internal bool ThrowOnReload { get; init; }

        public RecordingHotfixManager(HotfixReloadResult result)
        {
            _result = result;
            Current = result.Current;
        }

        public HotfixSnapshot Current { get; }

        public event EventHandler<HotfixReloadResult>? Reloaded
        {
            add { }
            remove { }
        }

        public ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default)
        {
            return new ValueTask<HotfixReloadResult>(_result);
        }

        public ValueTask<HotfixReloadResult> ValidateAsync(
            IHotfixAssemblySource source,
            CancellationToken cancellationToken = default)
        {
            return ValidateAsync(cancellationToken);
        }

        public ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            _reloadCalled.TrySetResult();
            if (ThrowOnReload) throw new IOException("Reload failed.");
            return new ValueTask<HotfixReloadResult>(_result);
        }

        public async Task<bool> WaitForReloadAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var completed = await Task.WhenAny(_reloadCalled.Task, Task.Delay(timeout, cancellationToken));
            return completed == _reloadCalled.Task;
        }
    }

    private sealed class BlockingHotfixManager : IHotfixManager
    {
        private readonly TaskCompletionSource _reloadStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseReload =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public Task SecondReload => _second.Task;
        public Task ReloadStarted => _reloadStarted.Task;

        public HotfixSnapshot Current => EmptySnapshot();

        public event EventHandler<HotfixReloadResult>? Reloaded
        {
            add { }
            remove { }
        }

        public ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default) =>
            new(SuccessResult());

        public ValueTask<HotfixReloadResult> ValidateAsync(
            IHotfixAssemblySource source,
            CancellationToken cancellationToken = default) =>
            ValidateAsync(cancellationToken);

        public async ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _attempts) == 2) _second.TrySetResult();
            _reloadStarted.TrySetResult();
            await _releaseReload.Task;
            return SuccessResult();
        }

        public void ReleaseReload() => _releaseReload.TrySetResult();
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = new();
        private readonly TaskCompletionSource _warningLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var entry = new LogEntry(logLevel, formatter(state, exception), exception);
            lock (_gate)
            {
                _entries.Add(entry);
            }

            if (entry.Level == LogLevel.Warning)
            {
                _warningLogged.TrySetResult();
            }
        }

        public async Task<bool> WaitForWarningAsync(
            string messageFragment,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var completed = await Task.WhenAny(_warningLogged.Task, Task.Delay(timeout, cancellationToken));
            return completed == _warningLogged.Task &&
                Entries.Any(entry =>
                    entry.Level == LogLevel.Warning &&
                    entry.Message.Contains(messageFragment, StringComparison.Ordinal));
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);
}
