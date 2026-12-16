using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Sessions;

namespace Lakona.Game.Server.ReliablePush;

internal interface IReliablePushRuntime
{
    ValueTask<ClientNotificationStatus> PublishGeneratedAsync<TCallback, TPayload>(
        GameSessionKey session,
        int serviceId,
        int methodId,
        string methodName,
        TPayload payload,
        CancellationToken cancellationToken = default)
        where TCallback : class;

    ValueTask<ClientNotificationStatus> PublishAsync(
        GameSessionKey session,
        ClientNotificationCommand command,
        CancellationToken cancellationToken = default);

    ValueTask<bool> TryReplayAsync(
        GameSessionKey session,
        string connectionId,
        CancellationToken cancellationToken = default);
}
