using Lakona.Game.Server.Health;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;

namespace Lakona.Game.Server.Sessions;

internal sealed class GameHandshakeRpcGate(
    GameHandshakeConnectionStateRegistry states,
    IGameSessionRegistry? sessions = null,
    LakonaServerReadinessState? readiness = null) : IRpcSessionRequestGate
{
    public async ValueTask<RpcSessionRequestGateResult> EvaluateAsync(
        RpcSessionRequestGateContext context,
        CancellationToken cancellationToken = default)
    {
        var connectionId = context.Connection.ConnectionId;
        var framework = context.ServiceId == GameHandshakeRpc.ServiceId;
        var handshake = framework && context.MethodId == GameHandshakeRpc.HandshakeMethodId;
        if (!handshake && !states.IsComplete(connectionId))
            return RpcSessionRequestGateResult.Deny("HandshakeRequired");
        // Recovery has its own binding checks and must progress while business admission is closed.
        if (framework)
        {
            GameResponsePublications.Begin(context, null);
            return RpcSessionRequestGateResult.Allow;
        }
        if (readiness?.ListenerFailure is not null)
            return RpcSessionRequestGateResult.Deny("NodeUnavailable", RpcStatus.InternalError);
        GameSessionKey? session = null;
        if (sessions is not null)
        {
            session = await sessions.GetCurrentSessionAsync(connectionId, cancellationToken).ConfigureAwait(false);
            if (session is not null && await sessions.IsReliableReplayPendingAsync(session.Value, cancellationToken).ConfigureAwait(false))
                return RpcSessionRequestGateResult.Deny("ReliableReplayPending");
        }
        GameResponsePublications.Begin(context, session);
        return RpcSessionRequestGateResult.Allow;
    }
}
