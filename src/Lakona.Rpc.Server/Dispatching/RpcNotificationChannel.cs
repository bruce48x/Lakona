using System.ComponentModel;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Server;

/// <summary>
///     Generated-support channel for notifications bound to one RPC connection.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcNotificationChannel
{
    private readonly RpcSession _session;
    private readonly RpcNotificationWrites _writes;

    internal RpcNotificationChannel(RpcSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _writes = session.NotificationWrites;
    }

    public ValueTask SendAsync<TPayload>(
        int serviceId,
        int methodId,
        TPayload payload,
        RpcPushMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return _session.SendNotificationAsync(
            serviceId,
            methodId,
            payload,
            metadata,
            cancellationToken,
            _writes);
    }

    public ValueTask SendRawAsync<TPayload>(
        int serviceId,
        int methodId,
        ReadOnlyMemory<byte> payload,
        RpcPushMetadata? metadata,
        CancellationToken cancellationToken)
    {
        return _session.SendRawNotificationAsync<TPayload>(serviceId, methodId, payload, metadata, cancellationToken,
            writes: _writes);
    }

    public ValueTask SendRawAsync(
        int serviceId,
        int methodId,
        ReadOnlyMemory<byte> payload,
        RpcPushMetadata? metadata = null,
        CancellationToken cancellationToken = default)
    {
        return _session.SendRawNotificationAsync<object>(
            serviceId,
            methodId,
            payload,
            metadata,
            cancellationToken,
            capture: false,
            writes: _writes);
    }
}
