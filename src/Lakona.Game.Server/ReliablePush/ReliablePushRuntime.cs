using Lakona.Game.Abstractions;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Core;

namespace Lakona.Game.Server.ReliablePush;

internal sealed class ReliablePushRuntime : IReliablePushRuntime
{
    private readonly IReliablePushReplayBuffer _history;
    private readonly GameConnectionDeliveryPolicyRegistry? _policies;
    private readonly GameHandshakeConnectionStateRegistry? _connections;
    private readonly LocalClientNotificationCommandDispatcher _localDispatcher;
    private readonly IGameSessionRegistry _sessions;
    private readonly ClientNotificationCommandFactory _commands;

    public ReliablePushRuntime(
        IReliablePushReplayBuffer history,
        LocalClientNotificationCommandDispatcher localDispatcher,
        IGameSessionRegistry sessions,
        ClientNotificationCommandFactory commands,
        GameConnectionDeliveryPolicyRegistry? policies = null,
        GameHandshakeConnectionStateRegistry? connections = null)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _policies = policies;
        _connections = connections;
        _localDispatcher = localDispatcher ?? throw new ArgumentNullException(nameof(localDispatcher));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _commands = commands ?? throw new ArgumentNullException(nameof(commands));
    }

    public async ValueTask<ClientNotificationStatus> PublishAsync(
        GameSessionKey session,
        ClientNotificationCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!await _sessions.GetReliablePushPolicyAsync(session, cancellationToken).ConfigureAwait(false))
        {
            command.Metadata = null;
            return await _localDispatcher.DispatchAsync(command, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrEmpty(command.SerializerProfile) || command.Payload is null)
            return ClientNotificationStatus.Failed;

        return await PublishReliableAsync(session, command, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ClientNotificationStatus> PublishReliableAsync(
        GameSessionKey session,
        ClientNotificationCommand command,
        CancellationToken cancellationToken)
    {
        var immediateStatus = ClientNotificationStatus.RouteNotFound;
        var sequence = await _history.TryPublishAsync(session, CreateRecordKind(command), command,
            () => _localDispatcher.MatchesSessionProfileAsync(session, command, cancellationToken),
            DeliverAsync, cancellationToken, ClientNotificationSize.RetainedBytes(command)).ConfigureAwait(false);
        return sequence.HasValue ? immediateStatus : ClientNotificationStatus.Failed;

        async ValueTask DeliverAsync(ReliablePushRecord record)
        {
            // Capture the destination first. A rebind cannot redirect a live write onto
            // a replacement that is still waiting for the recovery heartbeat.
            var connectionId = await _sessions.GetConnectionIdAsync(session, cancellationToken).ConfigureAwait(false);
            if (await _sessions.IsReliableReplayPendingAsync(session, cancellationToken).ConfigureAwait(false))
            {
                immediateStatus = record.Retained ? ClientNotificationStatus.Retained : ClientNotificationStatus.Failed;
                return;
            }
            if (connectionId is null)
            {
                immediateStatus = ClientNotificationStatus.CallbackUnavailable;
                return;
            }
            try
            {
                immediateStatus = await DispatchRecordAsync(session, record, connectionId, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // A failed live write leaves an actual hole. Recover this connection
                // through its ticket instead of letting later sends race past the hole.
                if (immediateStatus != ClientNotificationStatus.Accepted)
                    _connections?.TryClose(connectionId);
            }
        }
    }

    public async ValueTask<ClientNotificationStatus> PublishGeneratedAsync<TCallback, TPayload>(
        GameSessionKey session,
        int serviceId,
        int methodId,
        string methodName,
        TPayload payload,
        CancellationToken cancellationToken = default)
        where TCallback : class
    {
        if (!await _sessions.GetReliablePushPolicyAsync(session, cancellationToken).ConfigureAwait(false))
        {
            return await _localDispatcher.DispatchGeneratedAsync<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                payload,
                cancellationToken).ConfigureAwait(false);
        }

        var command = await _commands.CreateAsync<TCallback, TPayload>(
            session, serviceId, methodId, methodName, payload, remoteGateway: null, cancellationToken)
            .ConfigureAwait(false);
        return await PublishReliableAsync(session, command, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> TryReplayAsync(
        GameSessionKey session, string connectionId, CancellationToken cancellationToken = default)
    {
        if (!await _sessions.GetReliablePushPolicyAsync(session, cancellationToken).ConfigureAwait(false))
            return true;

        return await _history.TryReplayAsync(session, GetPendingCursorAsync, async record =>
        {
            if (await _sessions.GetConnectionIdAsync(session, cancellationToken).ConfigureAwait(false) != connectionId)
                throw new InvalidOperationException("The connection was replaced during reliable replay.");

            var status = await DispatchRecordAsync(session, record, connectionId, cancellationToken).ConfigureAwait(false);
            if (status != ClientNotificationStatus.Accepted)
                throw new InvalidOperationException($"Reliable replay could not send sequence {record.Sequence}: {status}.");
        }, async () =>
        {
            if (!await _sessions.TryMarkReliableReplayReadyAsync(session, connectionId, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The connection can no longer complete reliable replay.");
        }, cancellationToken).ConfigureAwait(false);

        async ValueTask<long?> GetPendingCursorAsync()
        {
            var pending = await _sessions.IsReliableReplayPendingAsync(session, cancellationToken).ConfigureAwait(false);
            if (await _sessions.GetCurrentSessionAsync(connectionId, cancellationToken).ConfigureAwait(false) != session)
                throw new InvalidOperationException("The connection no longer owns the replay binding.");
            if (!pending) return null;
            return _policies?.GetBindingPolicy(connectionId).LastReceivedSequence ?? 0;
        }
    }

    private async ValueTask<ClientNotificationStatus> DispatchRecordAsync(
        GameSessionKey session,
        ReliablePushRecord record,
        string connectionId,
        CancellationToken cancellationToken)
    {
        if (record.Payload is not ClientNotificationCommand command)
        {
            return ClientNotificationStatus.Failed;
        }

        command.Metadata = new ClientNotificationMetadata
        {
            Type = LakonaInternalCodec.ReliablePushMetadataType,
            Payload = LakonaInternalCodec.EncodeReliablePushMetadata(new ReliablePushMetadata(
                session.SessionId,
                ReliablePushSequence.From(record.Sequence),
                record.Kind))
        };

        return await _localDispatcher.DispatchAsync(command, connectionId, cancellationToken).ConfigureAwait(false);
    }

    private static string CreateRecordKind(ClientNotificationCommand command)
    {
        var contract = command.CallbackContractType;
        var assemblySeparator = contract.IndexOf(',', StringComparison.Ordinal);
        if (assemblySeparator > 0)
        {
            contract = contract[..assemblySeparator];
        }

        if (string.IsNullOrWhiteSpace(contract))
        {
            return string.IsNullOrWhiteSpace(command.MethodName)
                ? "notification"
                : command.MethodName;
        }

        return string.IsNullOrWhiteSpace(command.MethodName)
            ? contract
            : contract + "." + command.MethodName;
    }
}
