using Lakona.Game.Abstractions.Sessions;

namespace Lakona.Game.Server.Sessions;

internal interface IGameSessionEstablishedNotifier
{
    ValueTask NotifyAsync(
        string connectionId,
        GameSessionEstablished established,
        CancellationToken cancellationToken = default);
}

internal sealed class GameSessionEstablishedNotifier(
    GameFrameworkConnectionRegistry connections,
    GameSessionEstablishedAcknowledgements acknowledgements) : IGameSessionEstablishedNotifier
{
    public ValueTask NotifyAsync(
        string connectionId,
        GameSessionEstablished established,
        CancellationToken cancellationToken = default)
    {
        var connection = connections.Get(connectionId);
        if (connection is null)
        {
            throw new InvalidOperationException(
                $"RPC connection '{connectionId}' is not available for game session establishment.");
        }
        return NotifyAndWaitAsync(connectionId, connection, established, cancellationToken);
    }

    private async ValueTask NotifyAndWaitAsync(
        string connectionId,
        Lakona.Rpc.Server.RpcNotificationChannel connection,
        GameSessionEstablished established,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var acknowledgement = acknowledgements.WaitAsync(connectionId, timeout.Token);
        try
        {
            // Disconnect can remove the channel just before the waiter is registered.
            if (!ReferenceEquals(connections.Get(connectionId), connection))
                throw new OperationCanceledException("Game connection closed before session establishment.");
            await connection.SendRawAsync(
                GameSessionNotificationRpcIds.ServiceId,
                GameSessionNotificationRpcIds.EstablishedNotificationId,
                Lakona.Game.Abstractions.LakonaInternalCodec.EncodeGameSessionEstablished(established),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            await acknowledgement.ConfigureAwait(false);
        }
        finally
        {
            // The token registration removes exactly this waiter. A subsequent
            // binding can already own the same connection after an early ACK.
            timeout.Cancel();
        }
    }
}

internal sealed class NoopGameSessionEstablishedNotifier : IGameSessionEstablishedNotifier
{
    public ValueTask NotifyAsync(
        string connectionId,
        GameSessionEstablished established,
        CancellationToken cancellationToken = default) => default;
}
