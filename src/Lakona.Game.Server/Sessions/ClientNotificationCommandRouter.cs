using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.ReliablePush;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Sessions;

internal sealed partial class ClientNotificationCommandRouter : IClientNotificationCommandRouter, IDisposable, IAsyncDisposable
{
    internal const int DefaultCapacityPerSession = 256;
    internal const int DefaultTotalCapacity = 65_536;

    private readonly IReliablePushRuntime? _localOwner;
    private readonly ClientNotificationCommandFactory _commands;
    private readonly IGameSessionRegistry? _sessions;
    private readonly LocalClientNotificationCommandDispatcher? _localDispatcher;
    private readonly IClusterMembership? _membership;
    private readonly IClientNotificationRemoteDispatcher? _remoteDispatcher;
    private readonly NodeId? _localNode;
    private readonly ClientNotificationDiagnostics _diagnostics;
    private readonly int _capacityPerSession;
    private readonly int _totalCapacity;
    private readonly NotificationByteBudget<GameSessionKey> _byteBudget;

    public ClientNotificationCommandRouter(
        IReliablePushRuntime localOwner,
        ClientNotificationCommandFactory commands,
        IClusterMembership? membership = null,
        IClientNotificationRemoteDispatcher? remoteDispatcher = null,
        NodeId? localNode = null,
        ILogger<ClientNotificationCommandRouter>? logger = null,
        int capacityPerSession = DefaultCapacityPerSession,
        int totalCapacity = DefaultTotalCapacity,
        IGameSessionRegistry? sessions = null,
        int maximumPendingBytesPerSession = 128 * 1024 * 1024,
        int maximumPendingBytesPerProcess = 512 * 1024 * 1024,
        TimeProvider? timeProvider = null)
    {
        _localOwner = localOwner ?? throw new ArgumentNullException(nameof(localOwner));
        _commands = commands;
        _sessions = sessions;
        _membership = membership;
        _remoteDispatcher = remoteDispatcher;
        _localNode = localNode;
        _diagnostics = new(logger, timeProvider);
        _capacityPerSession = ValidateCapacity(capacityPerSession);
        _totalCapacity = ValidateTotalCapacity(totalCapacity);
        _byteBudget = new(maximumPendingBytesPerSession, maximumPendingBytesPerProcess);
    }

    public ClientNotificationCommandRouter(
        LocalClientNotificationCommandDispatcher localDispatcher,
        ClientNotificationCommandFactory commands,
        IClusterMembership? membership = null,
        IClientNotificationRemoteDispatcher? remoteDispatcher = null,
        NodeId? localNode = null,
        ILogger<ClientNotificationCommandRouter>? logger = null,
        int capacityPerSession = DefaultCapacityPerSession,
        int totalCapacity = DefaultTotalCapacity,
        IGameSessionRegistry? sessions = null,
        int maximumPendingBytesPerSession = 128 * 1024 * 1024,
        int maximumPendingBytesPerProcess = 512 * 1024 * 1024,
        TimeProvider? timeProvider = null)
    {
        _localDispatcher = localDispatcher ?? throw new ArgumentNullException(nameof(localDispatcher));
        _commands = commands;
        _sessions = sessions;
        _membership = membership;
        _remoteDispatcher = remoteDispatcher;
        _localNode = localNode;
        _diagnostics = new(logger, timeProvider);
        _capacityPerSession = ValidateCapacity(capacityPerSession);
        _totalCapacity = ValidateTotalCapacity(totalCapacity);
        _byteBudget = new(maximumPendingBytesPerSession, maximumPendingBytesPerProcess);
    }

    public ClientNotificationStatus Enqueue(ClientNotificationCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var session = ToSessionKey(command);
        var reservation = _byteBudget.TryReserve(session, ClientNotificationSize.RetainedBytes(command));
        if (reservation is null) return ByteBackpressure();
        try
        {
            var status = EnqueueWorkItem(new CommandWorkItem(session, command) { Reservation = reservation });
            if (status != ClientNotificationStatus.Accepted) reservation.Dispose();
            return status;
        }
        catch { reservation.Dispose(); throw; }
    }

    public ClientNotificationStatus EnqueueGenerated<TCallback, TPayload>(
        GameSessionKey session,
        int serviceId,
        int methodId,
        string methodName,
        TPayload payload)
        where TCallback : class =>
        EnqueueWorkItem(
            new GeneratedWorkItem<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                methodName,
                payload));

    private async ValueTask AwaitPublicationAsync(ClientNotificationWorkItem item, string connectionId, CancellationToken ct)
    {
        if (_sessions is not null)
        {
            var origin = await _sessions.GetCurrentSessionAsync(connectionId, ct).ConfigureAwait(false);
            if (origin is not null && origin.Value != item.Session) return;
        }
        var status = await item.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        if (status != ClientNotificationStatus.Accepted)
            throw new InvalidOperationException($"Client notification publication failed: {status}.");
    }

    private async ValueTask<ClientNotificationStatus> DeliverCommandAsync(
        GameSessionKey session,
        ClientNotificationCommand command,
        CancellationToken cancellationToken)
    {
        if (_membership is null || _remoteDispatcher is null || _localNode is null)
        {
            return await DispatchLocalAsync(session, command, cancellationToken).ConfigureAwait(false);
        }

        var route = await ResolveAsync(session, cancellationToken).ConfigureAwait(false);
        if (route is null)
        {
            return MembershipSessionLocator.ClassifyMissing(session.SessionId, _membership);
        }

        if (route!.Node == _localNode.Value)
        {
            return await DispatchLocalAsync(session, command, cancellationToken).ConfigureAwait(false);
        }

        command.Metadata = null;
        return await _remoteDispatcher.DispatchAsync(route, command, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ClientNotificationStatus> DeliverGeneratedAsync<TCallback, TPayload>(
        GameSessionKey session,
        int serviceId,
        int methodId,
        string methodName,
        TPayload payload,
        CancellationToken cancellationToken)
        where TCallback : class
    {
        if (_membership is null || _remoteDispatcher is null || _localNode is null)
        {
            return await DispatchGeneratedLocalAsync<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                methodName,
                payload,
                cancellationToken).ConfigureAwait(false);
        }

        var route = await ResolveAsync(session, cancellationToken).ConfigureAwait(false);
        if (route is null)
        {
            return MembershipSessionLocator.ClassifyMissing(session.SessionId, _membership);
        }

        if (route!.Node == _localNode.Value)
        {
            return await DispatchGeneratedLocalAsync<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                methodName,
                payload,
                cancellationToken).ConfigureAwait(false);
        }

        var command = await _commands.CreateAsync<TCallback, TPayload>(
            session,
            serviceId,
            methodId,
            methodName,
            payload, route, cancellationToken).ConfigureAwait(false);
        using var reservation = _byteBudget.TryReserve(session, ClientNotificationSize.RetainedBytes(command));
        if (reservation is null) return ByteBackpressure();
        return await _remoteDispatcher.DispatchAsync(route, command, cancellationToken).ConfigureAwait(false);
    }

    private static ClientNotificationStatus ByteBackpressure()
    {
        ClientNotificationDiagnostics.RecordBackpressure(ClientNotificationBackpressureReason.PendingBytes);
        return ClientNotificationStatus.Backpressure;
    }

    private ValueTask<ClientNotificationStatus> DispatchLocalAsync(
        GameSessionKey session,
        ClientNotificationCommand command,
        CancellationToken cancellationToken) =>
        _localOwner is not null
            ? _localOwner.PublishAsync(session, command, cancellationToken)
            : _localDispatcher!.DispatchAsync(command, cancellationToken);

    private ValueTask<RouteLocation?> ResolveAsync(
        GameSessionKey session,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<RouteLocation?>(
            MembershipSessionLocator.TryResolve(session, _membership!, out var target)
                ? target
                : null);
    }

    private ValueTask<ClientNotificationStatus> DispatchGeneratedLocalAsync<TCallback, TPayload>(
        GameSessionKey session,
        int serviceId,
        int methodId,
        string methodName,
        TPayload payload,
        CancellationToken cancellationToken)
        where TCallback : class =>
        _localOwner is not null
            ? _localOwner.PublishGeneratedAsync<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                methodName,
                payload,
                cancellationToken)
            : _localDispatcher!.DispatchGeneratedAsync<TCallback, TPayload>(
                session,
                serviceId,
                methodId,
                payload,
                cancellationToken);

    private static int ValidateCapacity(int capacityPerSession)
    {
        if (capacityPerSession <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacityPerSession),
                capacityPerSession,
                "The client notification queue capacity must be greater than zero.");
        }

        return capacityPerSession;
    }

    private static int ValidateTotalCapacity(int totalCapacity)
    {
        if (totalCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(totalCapacity),
                totalCapacity,
                "The total client notification queue capacity must be greater than zero.");
        }

        return totalCapacity;
    }

    private static GameSessionKey ToSessionKey(ClientNotificationCommand command) =>
        new(command.OwnerKey, command.SessionId);

    private abstract class ClientNotificationWorkItem
    {
        protected ClientNotificationWorkItem(GameSessionKey session)
        {
            Session = session;
        }

        public GameSessionKey Session { get; }
        public IDisposable? Reservation { get; init; }
        public TaskCompletionSource<ClientNotificationStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public abstract ValueTask<ClientNotificationStatus> DeliverAsync(
            ClientNotificationCommandRouter router,
            CancellationToken cancellationToken);
    }

    private sealed class CommandWorkItem : ClientNotificationWorkItem
    {
        private readonly ClientNotificationCommand _command;

        public CommandWorkItem(GameSessionKey session, ClientNotificationCommand command)
            : base(session)
        {
            _command = command;
        }

        public override ValueTask<ClientNotificationStatus> DeliverAsync(
            ClientNotificationCommandRouter router,
            CancellationToken cancellationToken) =>
            router.DeliverCommandAsync(Session, _command, cancellationToken);
    }

    private sealed class GeneratedWorkItem<TCallback, TPayload> : ClientNotificationWorkItem
        where TCallback : class
    {
        private readonly int _serviceId;
        private readonly int _methodId;
        private readonly string _methodName;
        private readonly TPayload _payload;

        public GeneratedWorkItem(
            GameSessionKey session,
            int serviceId,
            int methodId,
            string methodName,
            TPayload payload)
            : base(session)
        {
            _serviceId = serviceId;
            _methodId = methodId;
            _methodName = methodName;
            _payload = payload;
        }

        public override ValueTask<ClientNotificationStatus> DeliverAsync(
            ClientNotificationCommandRouter router,
            CancellationToken cancellationToken) =>
            router.DeliverGeneratedAsync<TCallback, TPayload>(
                Session,
                _serviceId,
                _methodId,
                _methodName,
                _payload,
                cancellationToken);
    }
}
