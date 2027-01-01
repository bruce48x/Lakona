using System.Threading.Channels;
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using Microsoft.Extensions.Logging;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server.Observability;

namespace Lakona.Rpc.Server
{
    /// <summary>
    ///     Runtime for one accepted client connection.
    /// </summary>
    /// <remarks>
    ///     A session owns receive, dispatch, optional keepalive, and server push for one transport connection.
    ///     Generated server binders usually create session-scoped service instances through
    ///     <see cref="GetOrAddScopedService{TService}"/>. Regular server applications should use
    ///     <see cref="RpcServerHostBuilder"/> instead of constructing sessions directly.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal sealed class RpcSession : IAsyncDisposable
    {
        private readonly TrackedTaskCollection _inflightRequests = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Lazy<object>> _scopedServices = new();
        private readonly RpcConnectionChannel _connection;
        private readonly ServerRequestDispatcher _requestDispatcher;
        private readonly RpcServiceRegistry _registry;
        private readonly ITransport _transport;
        private readonly IRpcSerializer _serializer;
        private readonly RpcKeepAliveOptions _keepAlive;
        private readonly RpcServerLimits _limits;
        private readonly ILogger _logger;
        private readonly ILogger _requestLogger;
        private readonly bool _ownsTransport;
        private readonly SemaphoreSlim _requestConcurrencyGate;
        private readonly SemaphoreSlim _requestBudget;

        private SessionRun _run = new();
        internal RpcNotificationWrites NotificationWrites => _run.Notifications;
        private Task? _loop;
        private Task? _disposal;
        private int _started;
        private int _terminated;
        private Task? _transportDisposal;
        private Exception? _disconnectReason;

        /// <summary>
        ///     Creates a fully configured session.
        /// </summary>
        /// <param name="transport">Transport for this connection.</param>
        /// <param name="serializer">Serializer used for RPC payloads.</param>
        /// <param name="registry">Service registry used for all request dispatch.</param>
        /// <param name="connectionId">Stable connection id used in logs and scoped services.</param>
        /// <param name="ownsTransport">Whether disposing the session also disposes the transport.</param>
        /// <param name="keepAlive">Optional keepalive configuration.</param>
        /// <param name="logger">Optional host/session logger.</param>
        /// <param name="requestLogger">Optional request and notification logger.</param>
        /// <param name="limits">Optional request concurrency and queue limits.</param>
        /// <param name="requestGates">Optional per-session request admission gates.</param>
        /// <param name="remoteEndPoint">Optional endpoint supplied by the connection acceptor.</param>
        /// <param name="serviceExceptionHandler">Optional mapping for typed service exceptions.</param>
        /// <param name="openServiceScope">Optional framework invocation lease factory.</param>
        public RpcSession(
            ITransport transport,
            IRpcSerializer serializer,
            RpcServiceRegistry registry,
            string connectionId,
            bool ownsTransport,
            RpcKeepAliveOptions? keepAlive = null,
            ILogger? logger = null,
            ILogger? requestLogger = null,
            RpcServerLimits? limits = null,
            IReadOnlyList<IRpcSessionRequestGate>? requestGates = null,
            EndPoint? remoteEndPoint = null,
            RpcServiceExceptionHandler? serviceExceptionHandler = null,
            Func<IRpcServiceInvocationScope>? openServiceScope = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _ownsTransport = ownsTransport;
            _keepAlive = keepAlive ?? RpcKeepAliveOptions.Disabled;
            _logger = RpcDiagnosticLogger.Wrap(logger);
            _requestLogger = requestLogger is null ? _logger : RpcDiagnosticLogger.Wrap(requestLogger);
            _limits = limits?.Clone() ?? new RpcServerLimits();
            _limits.Validate();
            _requestConcurrencyGate = new SemaphoreSlim(
                _limits.MaxConcurrentRequestsPerSession,
                _limits.MaxConcurrentRequestsPerSession);
            checked
            {
                var requestBudget = _limits.MaxConcurrentRequestsPerSession + _limits.MaxQueuedRequestsPerSession;
                _requestBudget = new SemaphoreSlim(requestBudget, requestBudget);
            }
            _connection = new RpcConnectionChannel(_transport, _keepAlive);
            _requestDispatcher = new ServerRequestDispatcher(registry, requestGates, _connection, _requestLogger);
            _registry = registry;
            ServiceExceptionHandler = serviceExceptionHandler;
            OpenServiceScope = openServiceScope;
            ConnectionId = connectionId ?? throw new ArgumentNullException(nameof(connectionId));
            RemoteEndPoint = remoteEndPoint ?? ResolveRemoteEndPoint(_transport);
        }

        /// <summary>
        ///     Unique identifier for this connection session.
        /// </summary>
        public string ConnectionId { get; }

        internal RpcPayloadLogging? PayloadLogger { get; set; }

        internal void LogRequestReceived(RpcRequestFrame request, string? snapshot = null)
        {
            const string template = "RPC request received {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}; payloadBytes={PayloadBytes}";
            if (snapshot is not null)
                PayloadLogger!.Trace(template + " payload={Payload}", _registry.ResolveDisplayName(request.ServiceId, request.MethodId),
                    request.RequestId, request.ServiceId, request.MethodId, ConnectionId, request.Payload.Length, snapshot);
            else if (_requestLogger.IsEnabled(LogLevel.Trace))
                _requestLogger.LogTrace(template + ".", _registry.ResolveDisplayName(request.ServiceId, request.MethodId),
                    request.RequestId, request.ServiceId, request.MethodId, ConnectionId, request.Payload.Length);
        }

        internal RpcConnectionInfo ConnectionInfo => new(ConnectionId, RemoteEndPoint);

        internal RpcServiceExceptionHandler? ServiceExceptionHandler { get; }
        internal Func<IRpcServiceInvocationScope>? OpenServiceScope { get; }

        internal bool TryMapServiceException<TResponse>(
            RpcRequestFrame request, RpcServiceExceptionContext context, IRpcServiceInvocationScope? scope, out TResponse result)
        {
            _requestDispatcher.LogHandlerFailure(this, request, context.Exception);
            object? reply;
            try
            {
                var handler = scope is null ? ServiceExceptionHandler : scope.ExceptionHandler;
                reply = handler?.Invoke(context);
            }
            catch (Exception mappingError)
            {
                _requestLogger.LogError(mappingError,
                    "RPC service exception handler failed requestId={RequestId} connectionId={ConnectionId}.",
                    request.RequestId, ConnectionId);
                reply = null;
            }

            if (reply is TResponse typed)
            {
                result = typed;
                return true;
            }

            result = default!;
            return false;
        }

        internal void LogInvalidRequestPayload(RpcRequestFrame request, Exception exception)
        {
            _requestLogger.LogWarning(
                "RPC request payload could not be deserialized for {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}; payloadBytes={PayloadLength}; exceptionType={ExceptionType}.",
                _registry.ResolveDisplayName(request.ServiceId, request.MethodId),
                request.RequestId,
                request.ServiceId,
                request.MethodId,
                ConnectionId,
                request.Payload.Length,
                exception.GetType().Name);
        }

        /// <summary>
        ///     Remote endpoint of the connected client, if the underlying transport supports it.
        /// </summary>
        public EndPoint? RemoteEndPoint { get; private set; }

        public string? RemoteAddress => (RemoteEndPoint as IPEndPoint)?.Address.ToString();

        public int? RemotePort => (RemoteEndPoint as IPEndPoint)?.Port;

        public IRpcSerializer Serializer => _serializer;

        /// <summary>
        ///     Last UTC timestamp at which this session sent a frame.
        /// </summary>
        public DateTimeOffset LastSendAt => _connection.LastSendAt;

        /// <summary>
        ///     Last UTC timestamp at which this session received a frame.
        /// </summary>
        public DateTimeOffset LastReceiveAt => _connection.LastReceiveAt;

        /// <summary>
        ///     Raised when the session receive loop ends.
        /// </summary>
        public event Action<Exception?>? Disconnected;

        /// <summary>
        ///     Gets or creates a service instance scoped to this session and service id.
        /// </summary>
        /// <typeparam name="TService">Service implementation type.</typeparam>
        /// <param name="serviceId">Stable service id.</param>
        /// <param name="factory">Factory invoked once per session and service id.</param>
        /// <returns>The existing or newly created service instance.</returns>
        public TService GetOrAddScopedService<TService>(int serviceId, Func<RpcSession, TService> factory)
            where TService : class
        {
            ThrowIfDisposed();
            if (factory is null) throw new ArgumentNullException(nameof(factory));

            var activation = _scopedServices.GetOrAdd(
                serviceId,
                _ => new Lazy<object>(
                    () => factory(this)
                        ?? throw new InvalidOperationException($"Service factory returned null for service id {serviceId}."),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            return (TService)activation.Value;
        }

        /// <summary>
        ///     Sends a server-to-client notification.
        /// </summary>
        /// <typeparam name="TArg">Notification DTO type.</typeparam>
        /// <param name="serviceId">Stable service id.</param>
        /// <param name="methodId">Stable notification method id.</param>
        /// <param name="arg">Notification DTO instance.</param>
        /// <param name="ct">Cancellation token for the send operation.</param>
        public async ValueTask SendNotificationAsync<TArg>(int serviceId, int methodId, TArg arg, CancellationToken ct = default)
        {
            await SendNotificationAsync(serviceId, methodId, arg, metadata: null, ct).ConfigureAwait(false);
        }

        public async ValueTask SendNotificationAsync<TArg>(
            int serviceId,
            int methodId,
            TArg arg,
            RpcPushMetadata? metadata,
            CancellationToken ct = default,
            RpcNotificationWrites? writes = null)
        {
            ThrowIfDisposed();
            using var write = (writes ?? NotificationWrites).Enter(ct);
            using var writer = RpcEnvelopeCodec.BeginPushPayload(
                serviceId,
                methodId,
                metadata);
            if (typeof(TArg) != typeof(RpcVoid))
            {
                _serializer.Serialize(writer, arg);
            }

            var payloadLength = writer.PayloadLength;
            using var bytes = RpcEnvelopeCodec.CompletePayload(writer);
            LogNotificationSent(serviceId, methodId, payloadLength, PayloadLogger?.Capture(arg));
            await SendFrameAsyncSerialized(bytes.Memory, write.Token).ConfigureAwait(false);
        }

        public async ValueTask SendRawNotificationAsync(
            int serviceId,
            int methodId,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default)
        {
            await SendRawNotificationAsync(
                serviceId,
                methodId,
                payload,
                metadata: null,
                cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask SendRawNotificationAsync(
            int serviceId,
            int methodId,
            ReadOnlyMemory<byte> payload,
            RpcPushMetadata? metadata,
            CancellationToken cancellationToken = default) =>
            await SendRawNotificationAsync(serviceId, methodId, payload, metadata, cancellationToken, NotificationWrites).ConfigureAwait(false);

        internal async ValueTask SendRawNotificationAsync(int serviceId, int methodId, ReadOnlyMemory<byte> payload,
            RpcPushMetadata? metadata, CancellationToken cancellationToken, RpcNotificationWrites writes)
        {
            ThrowIfDisposed();
            using var write = writes.Enter(cancellationToken);
            using var writer = RpcEnvelopeCodec.BeginPushPayload(
                serviceId,
                methodId,
                metadata);
            writer.Write(payload.Span);
            using var bytes = RpcEnvelopeCodec.CompletePayload(writer);
            // Diagnostics must not run an extra deserializer against already encoded bytes.
            LogNotificationSent(serviceId, methodId, payload.Length, snapshot: null);
            await SendFrameAsyncSerialized(bytes.Memory, write.Token).ConfigureAwait(false);
        }

        private void LogNotificationSent(int serviceId, int methodId, int payloadBytes, string? snapshot)
        {
            if (snapshot is not null)
            {
                PayloadLogger!.Trace("RPC notification sent {RpcMethod} serviceId={ServiceId} methodId={MethodId} payloadBytes={PayloadBytes} connectionId={ConnectionId} payload={Payload}",
                    _registry.ResolveNotificationName(serviceId, methodId), serviceId, methodId, payloadBytes, ConnectionId, snapshot);
                return;
            }
            if (!_requestLogger.IsEnabled(LogLevel.Trace)) return;
            _requestLogger.LogTrace(
                "RPC notification sent {RpcMethod} serviceId={ServiceId} methodId={MethodId} payloadBytes={PayloadBytes} connectionId={ConnectionId}.",
                _registry.ResolveNotificationName(serviceId, methodId),
                serviceId,
                methodId,
                payloadBytes,
                ConnectionId);
        }

        /// <summary>
        ///     Connects the transport and starts the session receive loop.
        /// </summary>
        /// <param name="ct">Cancellation token for the initial transport connection.</param>
        /// <exception cref="InvalidOperationException">Thrown when the session has already been started.</exception>
        public async ValueTask StartAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _terminated) != 0)
                throw new InvalidOperationException("RpcSession cannot be restarted after it has stopped.");

            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                throw new InvalidOperationException("RpcSession already started.");

            try
            {
                await _transport.ConnectAsync(ct).ConfigureAwait(false);
                _connection.ResetActivity();
                RemoteEndPoint ??= ResolveRemoteEndPoint(_transport);
                // A remote close permits another run. Never reopen an old notification
                // channel or reuse the completed request queue on the next connection.
                if (_run.Completed)
                {
                    _run.Dispose();
                    _run = new SessionRun();
                }
                _loop = LoopAsync(_run);
            }
            catch
            {
                _loop = null;
                Interlocked.Exchange(ref _started, 0);
                throw;
            }
        }

        /// <summary>
        ///     Waits until all session-owned background work and in-flight requests complete.
        /// </summary>
        public async ValueTask WaitForCompletionAsync()
        {
            if (_loop is null)
                return;

            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        ///     Starts the session, waits for completion, and stops it in a finally block.
        /// </summary>
        /// <param name="ct">Cancellation token linked to the session loop.</param>
        public async ValueTask RunAsync(CancellationToken ct = default)
        {
            await StartAsync(ct).ConfigureAwait(false);

            // StartAsync uses ct only for connection setup. RunAsync links the entire session.
            var cancellation = _run.Cancellation;
            using var externalCancellation = ct.Register(() =>
            {
                try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            });

            try
            {
                await WaitForCompletionAsync().ConfigureAwait(false);
            }
            finally
            {
                await StopAsync().ConfigureAwait(false);
            }
        }

        private sealed class SessionRun : IDisposable
        {
            public CancellationTokenSource Cancellation { get; } = new();
            public bool Completed { get; set; }
            public RpcNotificationWrites Notifications { get; }
            public Channel<(RpcRequestFrame Request, long StartedAt, RpcMethodDescriptor? MetricRoute)> Requests { get; } =
                Channel.CreateUnbounded<(RpcRequestFrame, long, RpcMethodDescriptor?)>(
                    new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

            public SessionRun() => Notifications = new RpcNotificationWrites(Cancellation.Token);

            public void Dispose() => Cancellation.Dispose();
        }

        private async Task LoopAsync(SessionRun run)
        {
            var serverCts = run.Cancellation;
            var ct = serverCts.Token;
            var requestLoop = ProcessRequestQueueAsync(ct);
            var keepAliveLoop = _keepAlive.Enabled
                ? KeepAliveLoopAsync(serverCts)
                : null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    TransportFrame frame;
                    try
                    {
                        frame = await _connection.ReceiveApplicationFrameAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (InvalidOperationException) when (!_transport.IsConnected)
                    {
                        break;
                    }

                    using (frame)
                    {
                        if (frame.Length == 0)
                        {
                            break;
                        }

                        var frameType = RpcEnvelopeCodec.PeekFrameType(frame.Span);
                        if (frameType != RpcFrameType.Request)
                            continue;

                        var req = RpcEnvelopeCodec.DecodeRequest(frame);
                        await EnqueueRequestProcessingAsync(req, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    SetDisconnectReason(ex);
                }
            }
            finally
            {
                var writes = run.Notifications.Close();
                CancelSessionLoop(serverCts);

                if (keepAliveLoop is not null)
                {
                    try
                    {
                        await keepAliveLoop.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (Exception ex)
                    {
                        SetDisconnectReason(ex);
                    }
                }

                run.Requests.Writer.TryComplete();
                await requestLoop.ConfigureAwait(false);
                await _inflightRequests.WaitAsync().ConfigureAwait(false);
                await writes.ConfigureAwait(false);
                await DisposeScopedServicesAsync().ConfigureAwait(false);
                var disconnectError = Interlocked.Exchange(ref _disconnectReason, null);
                run.Completed = true;
                Interlocked.Exchange(ref _started, 0);
                Disconnected?.Invoke(disconnectError);
            }
        }

        private async Task KeepAliveLoopAsync(CancellationTokenSource? serverCts)
        {
            if (serverCts is null)
                return;

            try
            {
                await _connection.RunKeepAliveAsync(
                    "RPC session keepalive timed out.",
                    ex =>
                    {
                        SetDisconnectReason(ex);
                        CancelSessionLoop(serverCts);
                    },
                    serverCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SetDisconnectReason(ex);
                CancelSessionLoop(serverCts);
                throw;
            }
        }

        private ValueTask EnqueueRequestProcessingAsync(RpcRequestFrame req, CancellationToken ct)
        {
            var startedAt = Stopwatch.GetTimestamp();
            // Classify once at admission. Unknown wire IDs never become metric
            // labels, even if registration changes while this request is queued.
            _registry.TryGetDescriptor(req.ServiceId, req.MethodId, out var metricRoute);
            RpcServerTelemetry.RecordRequestStarted(metricRoute);
            if (!_requestBudget.Wait(0))
            {
                _requestLogger.LogWarning(
                    "RPC request rejected {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId} error={ErrorMessage}",
                    _registry.ResolveDisplayName(req.ServiceId, req.MethodId),
                    req.RequestId,
                    RpcStatus.Overloaded,
                    req.ServiceId,
                    req.MethodId,
                    ConnectionId,
                    "RPC server is overloaded; request queue is full.");
                var requestId = req.RequestId;
                req.Dispose();
                return SendOverloadedResponseAsync(
                    requestId,
                    metricRoute,
                    startedAt,
                    ct);
            }

            if (!_run.Requests.Writer.TryWrite((req, startedAt, metricRoute)))
            {
                ReleaseRequest(req, enteredConcurrencyGate: false);
                RpcServerTelemetry.RecordRequestOutcome(metricRoute, RpcServerTelemetry.ConnectionClosedOutcome,
                    status: null, Stopwatch.GetElapsedTime(startedAt));
            }
            return default;
        }

        private async Task ProcessRequestQueueAsync(CancellationToken ct)
        {
            await foreach (var item in _run.Requests.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = ProcessRequestAsync(item.Request, item.StartedAt, item.MetricRoute, ct, entered);
                _inflightRequests.Track(task);
                await entered.Task.ConfigureAwait(false);
            }
        }

        private async Task ProcessRequestAsync(
            RpcRequestFrame req,
            long startedAt,
            RpcMethodDescriptor? metricRoute,
            CancellationToken ct,
            TaskCompletionSource<bool> entered)
        {
            var enteredConcurrencyGate = false;
            var outcome = RpcServerTelemetry.FailureOutcome;
            RpcStatus? status = null;
            try
            {
                await _requestConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);
                enteredConcurrencyGate = true;
                RpcServerTelemetry.RecordRequestQueueDuration(
                    metricRoute,
                    Stopwatch.GetElapsedTime(startedAt));

                status = await _requestDispatcher.DispatchAsync(this, req, ct, startedAt, () => entered.TrySetResult(true)).ConfigureAwait(false);
                outcome = RpcServerTelemetry.ResponseOutcome;
            }
            catch (Exception error)
            {
                // A request canceled while queued has not reached the dispatch
                // logger. Keep its wire identity available without metric labels.
                if (_requestLogger.IsEnabled(LogLevel.Trace)) _requestLogger.LogTrace(
                    "RPC request interrupted {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}.",
                    _registry.ResolveDisplayName(req.ServiceId, req.MethodId), req.RequestId, req.ServiceId, req.MethodId, ConnectionId);
                outcome = await HandleUnansweredRequestAsync(req.RequestId, error, ct).ConfigureAwait(false);
            }
            finally
            {
                entered.TrySetResult(true);
                var elapsed = Stopwatch.GetElapsedTime(startedAt);
                // Terminal listeners execute synchronously and can fail or block.
                // They must never own the payload or either request permit.
                ReleaseRequest(req, enteredConcurrencyGate);
                RpcServerTelemetry.RecordRequestOutcome(metricRoute, outcome, status, elapsed);
            }
        }

        private void ReleaseRequest(RpcRequestFrame request, bool enteredConcurrencyGate)
        {
            try { request.Dispose(); }
            finally
            {
                try
                {
                    if (enteredConcurrencyGate) _requestConcurrencyGate.Release();
                }
                finally { _requestBudget.Release(); }
            }
        }

        private async ValueTask SendOverloadedResponseAsync(
            uint requestId,
            RpcMethodDescriptor? metricRoute,
            long startedAt,
            CancellationToken ct)
        {
            var outcome = RpcServerTelemetry.FailureOutcome;
            try
            {
                await _requestDispatcher.SendOverloadedResponseAsync(requestId, ct).ConfigureAwait(false);
                outcome = RpcServerTelemetry.ResponseOutcome;
            }
            catch (Exception error)
            {
                outcome = await HandleUnansweredRequestAsync(requestId, error, ct).ConfigureAwait(false);
            }
            finally
            {
                RpcServerTelemetry.RecordRequestOutcome(
                    metricRoute,
                    outcome,
                    RpcStatus.Overloaded,
                    Stopwatch.GetElapsedTime(startedAt));
            }
        }

        private async ValueTask<string> HandleUnansweredRequestAsync(uint requestId, Exception error, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return error is OperationCanceledException ? RpcServerTelemetry.CanceledOutcome : RpcServerTelemetry.ConnectionClosedOutcome;

            // The dispatcher turns handler errors into responses. If the response path itself
            // fails, the peer can only finish its pending calls by observing the connection close.
            if (SetDisconnectReason(error))
            {
                _logger.LogWarning(error,
                    "Closing RPC connectionId={ConnectionId} after failing to complete request {RequestId}.",
                    ConnectionId, requestId);
                try { await AbortTransportAsync().ConfigureAwait(false); }
                catch (Exception abortError)
                {
                    _logger.LogError(abortError, "Failed to abort RPC connectionId={ConnectionId}.", ConnectionId);
                }
            }
            return RpcServerTelemetry.FailureOutcome;
        }

        private async ValueTask SendFrameAsyncSerialized(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            await _connection.SendAsync(frame, ct).ConfigureAwait(false);
        }

        /// <summary>
        ///     Requests session shutdown and waits for in-flight requests to complete.
        /// </summary>
        public async ValueTask StopAsync()
        {
            Interlocked.Exchange(ref _terminated, 1);
            var run = _run;
            var writes = run.Notifications.Close();
            var loop = _loop;
            CancelSessionLoop(run.Cancellation);

            if (loop is not null)
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }

            await _inflightRequests.WaitAsync().ConfigureAwait(false);
            await writes.ConfigureAwait(false);
            await DisposeScopedServicesAsync().ConfigureAwait(false);
        }

        internal async ValueTask AbortTransportAsync()
        {
            Interlocked.Exchange(ref _terminated, 1);
            // Signal cancellation immediately; a handler's cancellation callback must not
            // delay closing the transport and waking the remote caller.
            Task cancellation;
            try { cancellation = _run.Cancellation.CancelAsync(); }
            catch (ObjectDisposedException) { cancellation = Task.CompletedTask; }
            try
            {
                await DisposeOwnedTransportIfNeededAsync().ConfigureAwait(false);
            }
            finally
            {
                try { await cancellation.ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
        }

        private async ValueTask DisposeScopedServicesAsync()
        {
            foreach (var entry in _scopedServices)
            {
                if (!_scopedServices.TryRemove(entry.Key, out var activation) || !activation.IsValueCreated)
                    continue;

                object service;
                try
                {
                    service = activation.Value;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to resolve RPC serviceId={ServiceId} while releasing connectionId={ConnectionId}.", entry.Key, ConnectionId);
                    continue;
                }

                try
                {
                    if (service is IAsyncDisposable asyncDisposable)
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    else if (service is IDisposable disposable)
                        disposable.Dispose();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to release RPC serviceId={ServiceId} for connectionId={ConnectionId}.", entry.Key, ConnectionId);
                }
            }
        }

        /// <summary>
        ///     Stops the session and disposes owned resources.
        /// </summary>
        public ValueTask DisposeAsync() => JoinDisposal(ref _disposal, DisposeCoreAsync);

        private async ValueTask DisposeCoreAsync()
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await DisposeOwnedTransportIfNeededAsync().ConfigureAwait(false);
                }
                finally
                {
                    _requestConcurrencyGate.Dispose();
                    _requestBudget.Dispose();
                    _connection.Dispose();
                    _run.Dispose();
                }
            }
        }

        private ValueTask DisposeOwnedTransportIfNeededAsync() =>
            _ownsTransport ? JoinDisposal(ref _transportDisposal, _transport.DisposeAsync) : default;

        // Publish completion before invoking external code, including its synchronous
        // prefix. Abort must be able to start transport disposal while StopAsync drains.
        private static ValueTask JoinDisposal(ref Task? slot, Func<ValueTask> release)
        {
            if (Volatile.Read(ref slot) is { } existing)
                return new(existing);

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Interlocked.CompareExchange(ref slot, completion.Task, null) is { } concurrent)
                return new(concurrent);

            _ = CompleteAsync(completion, release);
            return new(completion.Task);

            static async Task CompleteAsync(TaskCompletionSource completion, Func<ValueTask> release)
            {
                try
                {
                    await release().ConfigureAwait(false);
                    completion.SetResult();
                }
                catch (Exception error) { completion.SetException(error); }
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposal) is not null)
                throw new ObjectDisposedException(nameof(RpcSession));
        }

        private static EndPoint? ResolveRemoteEndPoint(ITransport transport)
        {
            return (transport as IRemoteEndPointProvider)?.RemoteEndPoint;
        }

        private bool SetDisconnectReason(Exception ex) =>
            Interlocked.CompareExchange(ref _disconnectReason, ex, null) is null;

        private void CancelSessionLoop(CancellationTokenSource serverCts)
        {
            if (serverCts.IsCancellationRequested)
                return;

            try
            {
                serverCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException callbackError)
            {
                // The token is already canceled. Keep draining the requests that use it.
                if (!SetDisconnectReason(callbackError))
                    _logger.LogError(callbackError, "Cancellation callback failed while closing RPC connectionId={ConnectionId}.", ConnectionId);
            }
        }
    }
}
