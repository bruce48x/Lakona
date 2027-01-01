using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Server.ReliablePush;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lakona.Game.Server.Sessions;

public sealed class GameHeartbeatService : IGameHeartbeatService
{
    private readonly IGameSessionRegistry _sessions;
    private readonly IReliablePushRuntime? _reliablePush;
    private readonly IReadOnlyList<IGameSessionLifecycleHandler> _handlers = [];
    private readonly ILogger<GameHeartbeatService> _logger = NullLogger<GameHeartbeatService>.Instance;

    public GameHeartbeatService(IGameSessionRegistry sessions)
        : this(sessions, (IReliablePushRuntime?)null)
    {
    }

    public GameHeartbeatService(IGameSessionRegistry sessions, IServiceProvider services)
        : this(
            sessions,
            (services ?? throw new ArgumentNullException(nameof(services)))
                .GetService<IReliablePushRuntime>())
    {
        _handlers = services.GetServices<IGameSessionLifecycleHandler>().ToArray();
        _logger = services.GetService<ILogger<GameHeartbeatService>>() ?? _logger;
    }

    internal GameHeartbeatService(
        IGameSessionRegistry sessions,
        IReliablePushRuntime? reliablePush)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _reliablePush = reliablePush;
    }

    public async ValueTask<GameHeartbeatReply> HeartbeatAsync(
        string connectionId,
        GameHeartbeatRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.ProtocolVersion != 1)
        {
            return new GameHeartbeatReply
            {
                Status = GameHeartbeatStatus.StateLost,
                Message = "Unsupported heartbeat protocol version."
            };
        }

        var sessionId = request.SessionId;
        var result = await ReadBindingAsync(connectionId, sessionId, cancellationToken).ConfigureAwait(false);
        if (ResolveReply(result, sessionId) is { } reply)
            return reply;

        var session = result.Session!.Value;
        GameResponsePublications.Bound(connectionId, session);
        // A normal heartbeat must never resend the rolling history. Between
        // handshake and confirmation, new publications can advance its floor.
        var replay = await _sessions.IsReliableReplayPendingAsync(session, cancellationToken).ConfigureAwait(false);
        var replayFailed = replay &&
            (_reliablePush is null || !await _reliablePush.TryReplayAsync(session, connectionId, cancellationToken).ConfigureAwait(false));
        var resumed = replayFailed ? null :
            await _sessions.TakeResumedSessionAsync(session, connectionId, cancellationToken).ConfigureAwait(false);
        if (resumed is not null)
            await NotifyResumedAsync(resumed).ConfigureAwait(false);

        // Replay or a user callback can outlive the binding it was started for.
        if (replay || resumed is not null)
        {
            var current = await ReadBindingAsync(connectionId, sessionId, cancellationToken).ConfigureAwait(false);
            if (ResolveReply(current, sessionId) is { } changed)
                return changed;
        }

        if (replayFailed)
        {
            ReliablePushDiagnostics.RecordGap("replay");
            return new GameHeartbeatReply
            {
                Status = GameHeartbeatStatus.StateRefreshRequired,
                Message = "The reliable push history no longer covers the receive cursor."
            };
        }

        return new GameHeartbeatReply { Status = GameHeartbeatStatus.Ok };
    }

    private async ValueTask<GameSessionHeartbeatResult> ReadBindingAsync(
        string connectionId, string? sessionId, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _sessions.RecordHeartbeatAsync(
                connectionId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
            if (result.Status != GameSessionHeartbeatStatus.BindingPending ||
                string.IsNullOrWhiteSpace(sessionId) || result.Session?.SessionId != sessionId)
                return result;

            var changed = result.BindingChanged ??
                throw new InvalidOperationException("A pending session binding requires a change notification.");
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Only a matching, committed claim can proceed to replay and lifecycle callbacks.
    private static GameHeartbeatReply? ResolveReply(GameSessionHeartbeatResult result, string? sessionId)
    {
        if (result.Status == GameSessionHeartbeatStatus.Terminated)
            return new GameHeartbeatReply
            {
                Status = GameHeartbeatStatus.Terminated,
                Message = result.Termination?.Message
            };

        if (string.IsNullOrWhiteSpace(sessionId) &&
            result.Status is GameSessionHeartbeatStatus.ConnectionOnly or GameSessionHeartbeatStatus.BindingPending or
                GameSessionHeartbeatStatus.ActiveSession)
            return new GameHeartbeatReply { Status = GameHeartbeatStatus.Ok };

        if (result.Status == GameSessionHeartbeatStatus.ActiveSession && result.Session?.SessionId == sessionId)
            return null;

        return new GameHeartbeatReply
        {
            Status = GameHeartbeatStatus.StateLost,
            Message = result.Status == GameSessionHeartbeatStatus.ActiveSession
                ? "Client game session does not match the active server session."
                : "Game session state was lost."
        };
    }

    private async ValueTask NotifyResumedAsync(GameSessionSnapshot resumed)
    {
        var context = new GameSessionBindingContext(resumed.Session, resumed.ConnectionId)
        {
            BindingVersion = resumed.BindingVersion
        };
        foreach (var handler in _handlers)
        {
            try
            {
                await handler.OnSessionResumedAsync(context, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Game session-resumed lifecycle handler failed for {ConnectionId}.", resumed.ConnectionId);
            }
        }
    }
}
