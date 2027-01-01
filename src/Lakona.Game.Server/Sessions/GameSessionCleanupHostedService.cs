using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Sessions;

internal sealed class GameSessionCleanupHostedService : BackgroundService
{
    private readonly IGameSessionRegistry _directory;
    private readonly IGameSessionResumeTicketStore _tickets;
    private readonly IReadOnlyList<IGameSessionLifecycleHandler> _handlers;
    private readonly ILogger<GameSessionCleanupHostedService> _logger;
    private readonly SessionCleanupOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly GameSessionLifecycleBindings? _lifecycleBindings;

    public GameSessionCleanupHostedService(
        IGameSessionRegistry directory,
        IGameSessionResumeTicketStore tickets,
        SessionCleanupOptions options,
        IEnumerable<IGameSessionLifecycleHandler> handlers,
        ILogger<GameSessionCleanupHostedService> logger,
        TimeProvider timeProvider,
        GameSessionLifecycleBindings? lifecycleBindings = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _tickets = tickets ?? throw new ArgumentNullException(nameof(tickets));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _handlers = handlers?.ToArray() ?? throw new ArgumentNullException(nameof(handlers));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _lifecycleBindings = lifecycleBindings;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await CleanupOnceAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(GetInterval(), _timeProvider, stoppingToken).ConfigureAwait(false);
        }
    }

    public async ValueTask CleanupOnceAsync(CancellationToken cancellationToken = default)
    {
        var expirations = await _directory.ExpireSessionsAsync(
                _timeProvider.GetUtcNow(),
                cancellationToken)
            .ConfigureAwait(false);

        // The registry has already removed the entire batch. From here the
        // cleaner owns each ticket even if shutdown interrupts a callback.
        List<Exception>? revocationFailures = null;
        try
        {
            foreach (var expiration in expirations)
            {
                try
                {
                    await _tickets.RevokeAsync(expiration.Session, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    (revocationFailures ??= []).Add(ex);
                    continue;
                }

                if (cancellationToken.IsCancellationRequested ||
                    expiration.Kind == GameSessionExpirationKind.RetainedTermination ||
                    expiration.ConnectionId is not { } connectionId)
                {
                    continue;
                }

                var context = new GameSessionBindingContext(
                    expiration.Session,
                    connectionId);
                foreach (var handler in _handlers)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        await handler.OnSessionExpiredAsync(context, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "Game session-expired lifecycle handler failed for {ConnectionId}.",
                            connectionId);
                    }
                }
            }
        }
        finally
        {
            foreach (var expiration in expirations) _lifecycleBindings?.Remove(expiration.Session);
        }

        if (revocationFailures is not null)
            throw new AggregateException("Failed to revoke expired game session tickets.", revocationFailures);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private TimeSpan GetInterval()
    {
        return _options.Interval <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : _options.Interval;
    }

}
