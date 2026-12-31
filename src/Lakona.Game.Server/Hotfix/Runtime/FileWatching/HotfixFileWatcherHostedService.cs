using System.Security.Cryptography;
using System.Threading.Channels;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lakona.Game.Server.Hotfix;

public sealed class HotfixFileWatcherHostedService : IHostedService, IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly IHotfixManager _manager;
    private readonly HotfixFileWatcherOptions _options;
    private readonly ILogger<HotfixFileWatcherHostedService> _logger;
    private Session? _session;
    private Task _draining = Task.CompletedTask;
    private bool _disposed;

    public HotfixFileWatcherHostedService(
        IHotfixManager manager,
        IOptions<HotfixFileWatcherOptions> options,
        ILogger<HotfixFileWatcherHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _manager = manager;
        _options = options.Value;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session != null) return Task.CompletedTask;
            if (!_draining.IsCompleted) throw new InvalidOperationException("The previous watcher is still stopping.");

            Directory.CreateDirectory(_options.Directory);
            var changes = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            var watcher = new FileSystemWatcher(_options.Directory, _options.Filter);
            void Changed(object sender, FileSystemEventArgs args) => changes.Writer.TryWrite(args.FullPath);
            watcher.Changed += Changed;
            watcher.Created += Changed;
            watcher.Renamed += Changed;
            var lifetime = new CancellationTokenSource();
            try
            {
                watcher.EnableRaisingEvents = true;
                _session = new Session(watcher, changes.Writer, lifetime, WatchAsync(changes.Reader, lifetime.Token));
            }
            catch
            {
                watcher.Dispose();
                lifetime.Dispose();
                throw;
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Stop(false).WaitAsync(cancellationToken);

    public void Dispose() => Stop(true).GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(Stop(true));

    private Task Stop(bool dispose)
    {
        Session session;
        TaskCompletionSource completion;
        lock (_gate)
        {
            _disposed |= dispose;
            if (_session == null) return _draining;
            session = _session;
            _session = null;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _draining = completion.Task;
        }
        _ = session.CloseAsync(completion);
        return completion.Task;
    }

    private sealed record Session(
        FileSystemWatcher Watcher, ChannelWriter<string> Signals, CancellationTokenSource Lifetime, Task Worker)
    {
        internal async Task CloseAsync(TaskCompletionSource completion)
        {
            List<Exception>? errors = null;
            Task cancellation;
            // Fence pending and late signals before releasing the file handle.
            try { cancellation = Lifetime.CancelAsync(); }
            catch (Exception error) { cancellation = Task.FromException(error); }
            Signals.TryComplete();
            try { Watcher.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
            try { await cancellation.ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
            try { await Worker.ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
            try { Lifetime.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }

            if (errors is null) completion.TrySetResult();
            else completion.TrySetException(errors.Count == 1 ? errors[0] : new AggregateException(errors));
        }
    }

    private async Task WatchAsync(ChannelReader<string> changes, CancellationToken token)
    {
        var debounce = _options.Debounce <= TimeSpan.Zero ? DefaultDebounce : _options.Debounce;
        string? published = null;
        long generation = -1;
        try
        {
            while (await changes.WaitToReadAsync(token).ConfigureAwait(false))
            {
                var signal = await changes.ReadAsync(token).ConfigureAwait(false);
                while (true)
                {
                    await Task.Delay(debounce, token).ConfigureAwait(false);
                    if (!changes.TryRead(out var newer)) break;
                    signal = newer;
                }

                try
                {
                    var key = await CandidateAsync(signal, token).ConfigureAwait(false);
                    if (key != null && key == published && generation == _manager.Current.DispatchTableVersion)
                        continue;
                    token.ThrowIfCancellationRequested();
                    var result = await _manager.ReloadAsync(token).ConfigureAwait(false);
                    if (result.Succeeded)
                    {
                        published = key;
                        generation = result.Current.DispatchTableVersion;
                        continue;
                    }
                    published = null;
                    DiagnosticSink.Write(() => _logger.LogWarning("Hotfix file-watch reload failed: {Error}. Diagnostics: {Diagnostics}",
                        result.ErrorMessage, string.Join(Environment.NewLine, result.Diagnostics)));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    published = null;
                    DiagnosticSink.Write(() => _logger.LogWarning(error, "Hotfix file-watch reload threw an exception."));
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // Legacy signals have no digest. Use the actual loaded file when available.
    // An explicit reload through IHotfixManager always bypasses this coalescing.
    private async Task<string?> CandidateAsync(string signal, CancellationToken token)
    {
        var file = _manager.Current.SourcePath ?? Path.Combine(_options.Directory, "Server.Hotfix.dll");
        if (!File.Exists(file)) return null;
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        if (Path.GetFileName(signal) == "reload.signal" && new FileInfo(signal).Length <= 256)
        {
            var expected = (await File.ReadAllTextAsync(signal, token).ConfigureAwait(false)).Trim();
            if (expected.StartsWith("sha256:", StringComparison.Ordinal) &&
                !expected[7..].Equals(hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Hotfix signal and candidate differ. Rebuild with LakonaHotfixReload=true.");
        }
        return hash;
    }
}
