using System.Buffers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Lakona.Rpc.Core;
using Microsoft.Extensions.Logging;

namespace Lakona.Rpc.Client
{
    /// <summary>
    ///     Handles a serialized server-to-client notification payload.
    /// </summary>
    /// <param name="payload">Serialized notification payload.</param>
    public delegate ValueTask RpcNotificationPayloadHandler(ReadOnlyMemory<byte> payload);

    /// <summary>
    ///     Default client runtime for Lakona.Rpc request/response calls and server notification dispatch.
    /// </summary>
    /// <remarks>
    ///     The runtime owns background receive, notification, and keepalive loops after <see cref="StartAsync"/>.
    ///     Pushes and responses enter in receive order on the context bound at startup.
    ///     Incomplete notification awaits allow subsequent messages to enter.
    /// </remarks>
    public sealed class RpcClientRuntime : IAsyncDisposable, IRpcClient
    {
        private const long NotificationQueueCountWarningThreshold = 256;
        private const long NotificationQueueBytesWarningThreshold = 1024 * 1024;

        private readonly CancellationTokenSource _cts = new();
        // Network termination drains received messages; explicit disposal also cancels dispatch.
        private readonly CancellationTokenSource _dispatchCts = new();
        private readonly object _lifecycleGate = new();
        private Task? _startupCompletion;
        private Task? _disposal;
        private readonly TaskCompletionSource<bool> _cancellationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _cancellationError;
        private readonly TaskCompletionSource<bool> _sendsCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeSends;
        private bool _sendsStopped;
        private RpcClientConnectionState _connectionState;
        private readonly Queue<(RpcClientConnectionStateChange Change, Action<RpcClientConnectionStateChange> Observers)> _stateChanges = new();
        private bool _stateChangesDispatching;
        private readonly RpcConnectionChannel _connection;
        private readonly RpcPendingRequestCollection _pending = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int serviceId, int methodId), RegisteredNotificationHandler> _notificationHandlers = new();
        private readonly Channel<IDisposable> _messageQueue = Channel.CreateUnbounded<IDisposable>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });
        private readonly RpcClientScheduler _scheduler;
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public RpcClientScheduler Scheduler => _scheduler;
        private readonly TimeSpan _connectTimeout;
        private readonly ITransport _transport;
        private readonly IRpcSerializer _serializer;
        private readonly RpcKeepAliveOptions _keepAlive;
        private readonly ILogger _requestLogger;
        private readonly RpcPayloadLogging? _payloadLogger;
        private Func<RpcPushMetadata?, Action, CancellationToken, ValueTask>? _notificationReceiveMiddleware;

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public void SetNotificationReceiveMiddleware(Func<RpcPushMetadata?, Action, CancellationToken, ValueTask> middleware)
        {
            _notificationReceiveMiddleware = middleware ?? throw new ArgumentNullException(nameof(middleware));
        }

        /// <summary>True if shutdown skipped a queued push before dispatch entry.
        /// A resumable protocol cannot reuse the queue admission cursor in that case.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public bool HasDiscardedNotifications { get; private set; }

        private void DiscardMessage(IDisposable message)
        {
            if (message is RpcPushFrame) HasDiscardedNotifications = true;
            message.Dispose();
        }

        private int _disposed;
        private int _nextId;
        private int _started;
        private long _nextNotificationQueueBytesWarning =
            NotificationQueueBytesWarningThreshold;
        private long _nextNotificationQueueCountWarning =
            NotificationQueueCountWarningThreshold;
        private long _queuedNotificationBytes;
        private long _queuedNotificationCount;

        private Task? _recvLoop;
        private Task? _keepAliveLoop;
        private Task? _dispatchLoop;
        private SynchronizationContext? _dispatchContext;
        private SynchronizationContext? _configuredDispatchContext;
        private bool _hasConfiguredDispatchContext;

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public void SetDispatchSynchronizationContext(SynchronizationContext? context)
        {
            ThrowIfDisposed();
            if (Volatile.Read(ref _started) != 0) throw new InvalidOperationException("The dispatch context must be bound before starting.");
            _configuredDispatchContext = context;
            _hasConfiguredDispatchContext = true;
        }
        private Exception? _disconnectReason;

        /// <summary>
        ///     Creates a runtime from client options.
        /// </summary>
        /// <param name="options">Client options containing transport, serializer, keepalive, and security settings.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is null.</exception>
        public RpcClientRuntime(RpcClientOptions options)
            : this(
                (options ?? throw new ArgumentNullException(nameof(options))).CreateConfiguredTransport(),
                options.Serializer,
                options.KeepAlive,
                options.LoggerFactory)
        {
            _connectTimeout = options.ConnectTimeout;
            _payloadLogger = RpcPayloadLogging.Create(options.LoggerFactory, RpcClientRequestLogging.Category, options.PayloadLogging);
        }

        /// <summary>
        ///     Creates a runtime from explicit transport and serializer instances.
        /// </summary>
        /// <param name="transport">Connected or connectable transport used by the runtime.</param>
        /// <param name="serializer">Serializer used for RPC payloads.</param>
        /// <param name="keepAlive">Optional keepalive configuration.</param>
        /// <param name="loggerFactory">Optional logger factory for framework request and notification logs.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="transport"/> or <paramref name="serializer"/> is null.</exception>
        public RpcClientRuntime(
            ITransport transport,
            IRpcSerializer serializer,
            RpcKeepAliveOptions? keepAlive = null,
            ILoggerFactory? loggerFactory = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _serializer = serializer ?? throw new ArgumentNullException(nameof(serializer));
            _keepAlive = keepAlive ?? RpcKeepAliveOptions.Disabled;
            _requestLogger = RpcDiagnosticLogger.Create(loggerFactory, RpcClientRequestLogging.Category);
            _connection = new RpcConnectionChannel(_transport, _keepAlive);
            _scheduler = RpcClientScheduler.For(transport);
            _connectTimeout = _scheduler.DefaultConnectTimeout;
        }

        /// <summary>
        ///     Raised after receive, keepalive, and request sends stop and queued message dispatch ends.
        /// </summary>
        /// <remarks>
        ///     The event argument is the disconnect reason when one is available. A null value means a normal or
        ///     locally requested shutdown.
        /// </remarks>
        public event Action<Exception?>? Disconnected;

        /// <summary>Raised for each local connection state transition after subscribing.</summary>
        /// <remarks>
        /// Notifications are serialized outside runtime locks on the thread pool or single-threaded host loop. Subscriber failures
        /// are logged and isolated. The payload describes the transition; ConnectionState may already
        /// be newer. UI subscribers must marshal to their main thread. Startup and disposal do not
        /// wait for subscribers, and subscribing does not replay the current state.
        /// </remarks>
        public event Action<RpcClientConnectionStateChange>? ConnectionStateChanged;

        /// <summary>Gets the synchronized, locally observed connection lifecycle state.</summary>
        /// <remarks>
        /// Stopped is visible before queued work finishes draining and Disconnected is raised.
        /// Disposed means disposal has started, not that cleanup has completed. A state read does
        /// not guarantee remote liveness or that a subsequent RPC will succeed.
        /// </remarks>
        public RpcClientConnectionState ConnectionState
        {
            get { lock (_lifecycleGate) return _connectionState; }
        }

        /// <summary>
        ///     Raised when a server-to-client notification frame has no registered handler.
        /// </summary>
        public event Action<RpcUnhandledNotificationContext>? UnhandledNotificationReceived;

        /// <summary>
        ///     Raised when a registered notification handler throws.
        /// </summary>
        public event Action<RpcNotificationHandlerExceptionContext>? NotificationHandlerException;

        /// <summary>
        ///     Last UTC timestamp at which the runtime sent a frame.
        /// </summary>
        public DateTimeOffset LastSendAt => _connection.LastSendAt;

        /// <summary>
        ///     Last UTC timestamp at which the runtime received a frame.
        /// </summary>
        public DateTimeOffset LastReceiveAt => _connection.LastReceiveAt;

        /// <summary>
        ///     Last measured keepalive round-trip time, when RTT measurement is enabled.
        /// </summary>
        public TimeSpan? LastRtt => _connection.LastRtt;

        /// <summary>
        ///     Indicates whether the runtime stopped because keepalive timed out.
        /// </summary>
        public bool TimedOutByKeepAlive => _connection.TimedOut;

        /// <summary>
        ///     Connects the transport and starts background runtime loops.
        /// </summary>
        /// <param name="ct">Cancellation token for the initial transport connection.</param>
        /// <remarks>Disposal cancels and joins an outstanding connection attempt.</remarks>
        /// <exception cref="InvalidOperationException">Thrown when the runtime has already been started.</exception>
        /// <exception cref="ObjectDisposedException">Thrown when the runtime has been disposed.</exception>
        public async ValueTask StartAsync(CancellationToken ct = default)
        {
            var startup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lifecycleGate)
            {
                ThrowIfDisposed();
                if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                    throw new InvalidOperationException("RpcClient already started.");
                SetConnectionState(RpcClientConnectionState.Connecting);
                _startupCompletion = startup.Task;
                _dispatchContext = (_hasConfiguredDispatchContext ? _configuredDispatchContext : SynchronizationContext.Current)
                    ?? _scheduler.Context ?? new RpcDispatchSynchronizationContext();
            }

            try
            {
                using var connecting = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
                using var timeout = _scheduler.CancelAfter(connecting, _connectTimeout);
                try
                {
                    await _transport.ConnectAsync(connecting.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                    connecting.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException error) when (connecting.IsCancellationRequested &&
                    !ct.IsCancellationRequested && !_cts.IsCancellationRequested)
                {
                    throw new TimeoutException("RPC connection timed out.", error);
                }
                lock (_lifecycleGate)
                {
                    // A transport may finish connecting after cancellation. Never publish that connection.
                    connecting.Token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _disposed) != 0)
                        throw new OperationCanceledException("RPC client was disposed during connection.", connecting.Token);
                    _connection.ResetActivity();
                    _dispatchLoop = _scheduler.RunAsync(ProcessMessagesAsync);
                    _recvLoop = _scheduler.RunAsync(ReceiveLoopAsync);
                    if (_keepAlive.Enabled)
                        _keepAliveLoop = _scheduler.RunAsync(KeepAliveLoopAsync);
                    SetConnectionState(RpcClientConnectionState.Connected);
                }
            }
            catch
            {
                lock (_lifecycleGate)
                {
                    Interlocked.Exchange(ref _started, 0);
                    if (_connectionState != RpcClientConnectionState.Disposed)
                        SetConnectionState(RpcClientConnectionState.Stopped);
                }
                throw;
            }
            finally { startup.TrySetResult(true); }
        }

        /// <inheritdoc />
        public void RegisterNotificationHandler<TArg>(RpcNotificationMethod<TArg> method, Func<TArg, ValueTask> handler)
        {
            ThrowIfDisposed();
            if (handler is null) throw new ArgumentNullException(nameof(handler));
            var registered = _notificationHandlers.TryAdd((method.ServiceId, method.MethodId), new RegisteredNotificationHandler(typeof(TArg), payload =>
            {
                var value = typeof(TArg) == typeof(RpcVoid)
                    ? (TArg)(object)RpcVoid.Instance
                    : _serializer.Deserialize<TArg>(payload);
                LogNotificationReceived(method.ServiceId, method.MethodId, method.DisplayName, payload.Length, _payloadLogger?.Capture(value));
                return handler(value);
            }, method.DisplayName));

            if (!registered)
                throw new InvalidOperationException(
                    $"Notification handler already registered for {method.ServiceId}:{method.MethodId}.");
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public void RegisterRawNotificationHandler(
            int serviceId,
            int methodId,
            Func<ReadOnlyMemory<byte>, ValueTask> handler)
        {
            ThrowIfDisposed();
            if (handler is null) throw new ArgumentNullException(nameof(handler));

            var registered = _notificationHandlers.TryAdd((serviceId, methodId), new RegisteredNotificationHandler(
                typeof(ReadOnlyMemory<byte>),
                payload =>
                {
                    LogNotificationReceived(serviceId, methodId, null, payload.Length, null);
                    return handler(payload);
                }));

            if (!registered)
                throw new InvalidOperationException(
                    $"Notification handler already registered for {serviceId}:{methodId}.");
        }

        /// <summary>
        ///     Registers a synchronous handler for a server-to-client notification method.
        /// </summary>
        public void RegisterNotificationHandler<TArg>(RpcNotificationMethod<TArg> method, Action<TArg> handler)
        {
            if (handler is null) throw new ArgumentNullException(nameof(handler));
            RegisterNotificationHandler(method, arg =>
            {
                handler(arg);
                return default;
            });
        }

        /// <inheritdoc />
        public ValueTask<TResult> CallAsync<TArg, TResult>(RpcMethod<TArg, TResult> method, TArg? arg,
            CancellationToken ct = default)
        {
            return BeginCall(method.ServiceId, method.MethodId,
                id =>
                {
                    using var writer = RpcEnvelopeCodec.BeginRequestPayload(id, method.ServiceId, method.MethodId);
                    if (arg is not null) _serializer.Serialize(writer, arg);
                    return RpcEnvelopeCodec.CompletePayload(writer);
                },
                response =>
                {
                    var result = typeof(TResult) == typeof(RpcVoid)
                        ? (TResult)(object)RpcVoid.Instance
                        : _serializer.Deserialize<TResult>(response.Payload.Memory)!;
                    return result;
                }, ct, method.DisplayName, _payloadLogger is null ? null : () => _payloadLogger.Capture(arg));
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public ValueTask<TransportFrame> CallRawAsync(int serviceId, int methodId,
            ReadOnlyMemory<byte> payload, CancellationToken ct = default)
        {
            return BeginCall(serviceId, methodId,
                id => RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
                {
                    RequestId = id, ServiceId = serviceId, MethodId = methodId, Payload = payload
                }), response => response.Payload.Slice(0, response.Payload.Length), ct);
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public ValueTask<TransportFrame> CallRawAsync(int serviceId, int methodId,
            Action<IBufferWriter<byte>> writePayload, CancellationToken ct = default)
            => CallRawAsync(serviceId, methodId, writePayload, null, ct);

        /// <summary>Calls a raw method with a local diagnostic name, without changing its wire identity.</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public ValueTask<TransportFrame> CallRawAsync(int serviceId, int methodId,
            Action<IBufferWriter<byte>> writePayload, string? rpcMethod, CancellationToken ct)
        {
            if (writePayload is null) throw new ArgumentNullException(nameof(writePayload));
            return BeginCall(serviceId, methodId,
                id => RpcEnvelopeCodec.EncodeRequest(id, serviceId, methodId, writePayload),
                response => response.Payload.Slice(0, response.Payload.Length), ct, rpcMethod);
        }

        private ValueTask<T> BeginCall<T>(int serviceId, int methodId,
            Func<uint, TransportFrame> encode, Func<RpcResponseFrame, T> convert, CancellationToken ct, string? rpcMethod = null, Func<string?>? captureRequest = null)
        {
            ThrowIfDisposed();
            if (_cts.IsCancellationRequested)
                throw new InvalidOperationException("RPC connection has ended.", _disconnectReason);
            var startedAt = Stopwatch.GetTimestamp();
            var captureResponse = captureRequest is not null;
            var call = new RpcPendingRequestCollection.PendingCall<T>(response =>
            {
                var elapsed = GetElapsedTime(startedAt);
                string? snapshot = null;
                try
                {
                    if (response.Status != RpcStatus.Ok)
                        throw new RpcException(response.Status, response.ErrorMessage, response.RequestId, serviceId, methodId);
                    var result = convert(response);
                    if (captureResponse) snapshot = _payloadLogger!.Capture(result);
                    return result;
                }
                finally
                {
                    LogRequestCompleted(response.RequestId, serviceId, methodId, response.Status,
                        elapsed, response.ErrorMessage, rpcMethod, snapshot);
                }
            });
            uint id;
            // A connected socket does not imply that the runtime owns its receive
            // and dispatch loops yet. Publish the pending call and send together.
            lock (_lifecycleGate)
            {
                ThrowIfDisposed();
                if (_sendsStopped || _connection.TerminalWriteFailure is not null)
                    throw new InvalidOperationException("RPC connection has ended.", _disconnectReason ?? _connection.TerminalWriteFailure);
                if (_connectionState != RpcClientConnectionState.Connected)
                    throw new InvalidOperationException("Await StartAsync before making RPC calls.");
                id = _pending.Reserve(ref _nextId, call);
                if (call.Task.IsCompleted) return call.Task;
                _activeSends++;
            }
            TransportFrame? frame = null;
            var ownsSend = true;
            try
            {
                ct.ThrowIfCancellationRequested();
                frame = encode(id);
                var snapshot = captureRequest?.Invoke();
                if (snapshot is not null)
                    _payloadLogger!.Trace("RPC request sent {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} payload={Payload}",
                        ResolveName(rpcMethod, serviceId, methodId), id, serviceId, methodId, snapshot);
                else if (_requestLogger.IsEnabled(LogLevel.Trace))
                    _requestLogger.LogTrace("RPC request sent {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId}.", ResolveName(rpcMethod, serviceId, methodId), id, serviceId, methodId);
                // Sending owns the request frame; awaiting the response never waits for send completion first.
                call.SetCancellationRegistration(ct.Register(() => _pending.TryCancel(id, ct)));
                _ = SendRequestAsync(id, frame, ct);
                frame = null;
                ownsSend = false;
            }
            catch (Exception error) { _pending.Fail(id, error); }
            finally
            {
                frame?.Dispose();
                if (ownsSend) CompleteSend();
            }
            return call.Task;
        }

        private async Task SendRequestAsync(uint id, TransportFrame frame, CancellationToken ct)
        {
            try
            {
                using (frame)
                using (var sending = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                    : null)
                {
                    await SendFrameAsyncSerialized(frame.Memory, sending?.Token ?? _cts.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
                }
            }
            catch (Exception error)
            {
                // Connection shutdown drains received responses before failing remaining calls.
                // Its write cancellation must not win that race or replace the disconnect reason.
                if (_connection.TerminalWriteFailure is { } terminal) StopConnection(terminal);
                else if (!_cts.IsCancellationRequested) _pending.Fail(id, error);
            }
            finally { CompleteSend(); }
        }

        private void CompleteSend()
        {
            lock (_lifecycleGate)
            {
                if (--_activeSends == 0 && _sendsStopped)
                    _sendsCompleted.TrySetResult(true);
            }
        }

        /// <summary>
        ///     Stops background loops, cancels and joins request sends, fails pending requests,
        ///     and disposes the transport.
        /// </summary>
        /// <remarks>Concurrent callers await the same cleanup; running business handlers are not joined.</remarks>
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource<bool> completion;
            lock (_lifecycleGate)
            {
                if (_disposal is not null) return new ValueTask(_disposal);
                Volatile.Write(ref _disposed, 1);
                SetConnectionState(RpcClientConnectionState.Disposed);
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposal = completion.Task;
            }
            // Publish the shared completion before invoking any cancellation or transport callbacks.
            _ = DisposeCoreAsync(completion);
            return new ValueTask(completion.Task);
        }

        private async Task DisposeCoreAsync(TaskCompletionSource<bool> completion)
        {
            Exception? error = null;
            try
            {
                StopConnection();
                await _cancellationCompleted.Task.ConfigureAwait(_scheduler.IsSingleThreaded);
                error = _cancellationError;
                Cleanup(_dispatchCts.Cancel);
                Cleanup(() => _pending.Close(new ObjectDisposedException(nameof(RpcClientRuntime))));
                if (_startupCompletion is not null)
                    await _startupCompletion.ConfigureAwait(_scheduler.IsSingleThreaded);
                await JoinLoopAsync(_recvLoop).ConfigureAwait(_scheduler.IsSingleThreaded);
                await JoinLoopAsync(_keepAliveLoop).ConfigureAwait(_scheduler.IsSingleThreaded);
                _messageQueue.Writer.TryComplete();
                await JoinLoopAsync(_dispatchLoop).ConfigureAwait(_scheduler.IsSingleThreaded);
                await _sendsCompleted.Task.ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            catch (Exception failure) { error = CombineErrors(error, failure); }
            finally
            {
                try { await _transport.DisposeAsync().ConfigureAwait(_scheduler.IsSingleThreaded); }
                catch (Exception failure) { error = CombineErrors(error, failure); }
                Cleanup(_connection.Dispose);
                Cleanup(_cts.Dispose);
                Cleanup(_dispatchCts.Dispose);
            }

            if (error is null) completion.TrySetResult(true);
            else completion.TrySetException(error);

            void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception failure) { error = CombineErrors(error, failure); }
            }
        }

        private static Exception CombineErrors(Exception? earlier, Exception later) =>
            earlier is null ? later : new AggregateException(earlier, later);

        private async Task JoinLoopAsync(Task? loop)
        {
            if (loop is null) return;
            try { await loop.ConfigureAwait(_scheduler.IsSingleThreaded); }
            catch { } // The loop's terminal reason is published through Disconnected.
        }

        private async Task ReceiveLoopAsync()
        {
            var ct = _cts.Token;
            Exception? err = null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var frame = await _connection.ReceiveApplicationFrameAsync(ct).ConfigureAwait(_scheduler.IsSingleThreaded);
                    if (frame.IsEmpty)
                        throw new InvalidOperationException("Transport closed.");

                    var frameType = RpcEnvelopeCodec.PeekFrameType(frame.Span);
                    switch (frameType)
                    {
                        case RpcFrameType.Response:
                        {
                            var resp = RpcEnvelopeCodec.DecodeResponse(frame);
                            if (!_pending.Contains(resp.RequestId) || !_messageQueue.Writer.TryWrite(resp)) resp.Dispose();
                            break;
                        }
                        case RpcFrameType.Push:
                        {
                            var push = RpcEnvelopeCodec.DecodePush(frame);
                            var shouldWarn = TrackNotificationEnqueued(
                                push,
                                out var queuedCount,
                                out var queuedBytes);
                            var enqueued = false;
                            try
                            {
                                void Enqueue()
                                {
                                    if (enqueued) throw new InvalidOperationException("A notification can only be admitted once.");
                                    if (!_messageQueue.Writer.TryWrite(push)) throw new InvalidOperationException("Notification queue closed.");
                                    enqueued = true;
                                }
                                var middleware = _notificationReceiveMiddleware;
                                if (middleware is null) Enqueue();
                                else await middleware(push.Metadata, Enqueue, ct).ConfigureAwait(_scheduler.IsSingleThreaded);
                                if (enqueued && shouldWarn) LogNotificationBacklog(push, queuedCount, queuedBytes);
                            }
                            finally
                            {
                                if (!enqueued) { TrackNotificationDequeued(push); push.Dispose(); }
                            }

                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    err = ex;
            }
            finally
            {
                StopConnection(err);
                _messageQueue.Writer.TryComplete();
            }
        }

        private async Task ProcessMessagesAsync()
        {
            Exception? error = null;
            try
            {
                // ReadAllAsync internally suppresses context capture. Await the readiness signal
                // directly so a host without a worker pool can resume on its own loop.
                while (await _messageQueue.Reader.WaitToReadAsync(_dispatchCts.Token).ConfigureAwait(_scheduler.IsSingleThreaded))
                {
                    var previousWasResponse = false;
                    while (_messageQueue.Reader.TryRead(out var message))
                    {
                        if (message is RpcPushFrame queuedPush) TrackNotificationDequeued(queuedPush);
                        // An awaited response can post its caller to the player context.
                        // Queue a following push behind that continuation, but batch adjacent
                        // pushes and adjacent replies instead of spending a frame per message.
                        var defer = previousWasResponse && message is RpcPushFrame;
                        previousWasResponse = message is RpcResponseFrame;
                        try { await DispatchOnContextAsync(() => DispatchMessage(message), defer).ConfigureAwait(_scheduler.IsSingleThreaded); }
                        catch { DiscardMessage(message); throw; }
                    }
                }
            }
            catch (OperationCanceledException) when (_dispatchCts.IsCancellationRequested) { }
            catch (Exception ex) { error = ex; }
            finally
            {
                StopConnection(error);
                await _cancellationCompleted.Task.ConfigureAwait(_scheduler.IsSingleThreaded);
                if (_startupCompletion is not null)
                    await _startupCompletion.ConfigureAwait(_scheduler.IsSingleThreaded);
                // Stop the producer before releasing queued frames or publishing the terminal event.
                await JoinLoopAsync(_recvLoop).ConfigureAwait(_scheduler.IsSingleThreaded);
                await JoinLoopAsync(_keepAliveLoop).ConfigureAwait(_scheduler.IsSingleThreaded);
                await _sendsCompleted.Task.ConfigureAwait(_scheduler.IsSingleThreaded);
                while (_messageQueue.Reader.TryRead(out var message))
                {
                    if (message is RpcPushFrame push) TrackNotificationDequeued(push);
                    DiscardMessage(message);
                }
                _pending.Close(Volatile.Read(ref _disposed) != 0
                    ? new ObjectDisposedException(nameof(RpcClientRuntime))
                    : _disconnectReason ?? new InvalidOperationException("Transport closed."));
                var observers = Disconnected;
                if (observers is not null)
                {
                    foreach (Action<Exception?> observer in observers.GetInvocationList())
                    {
                        try { observer(_disconnectReason); }
                        catch (Exception ex) { _requestLogger.LogError(ex, "RPC disconnect subscriber failed."); }
                    }
                }
            }
        }

        private async Task DispatchOnContextAsync(Action action, bool defer)
        {
            if (_scheduler.IsSingleThreaded && !defer && SynchronizationContext.Current == _dispatchContext)
            {
                // The queue already woke us on the player thread. Avoid one frame per RPC.
                action();
                return;
            }
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var state = 0;
            using var canceled = _dispatchCts.Token.Register(() =>
            {
                if (Interlocked.CompareExchange(ref state, 2, 0) == 0) completion.TrySetCanceled();
            });
            _dispatchContext!.Post(_ =>
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                try { action(); completion.TrySetResult(true); }
                catch (Exception error) { completion.TrySetException(error); }
            }, null);
            await completion.Task.ConfigureAwait(_scheduler.IsSingleThreaded);
        }

        private void DispatchMessage(IDisposable message)
        {
            if (_dispatchCts.IsCancellationRequested) { DiscardMessage(message); return; }
            if (message is RpcResponseFrame response) { _pending.Complete(response); return; }
            // Processing owns the frame and reports handler failures; disposal does not join business handlers.
            _ = ProcessPushAsync((RpcPushFrame)message);
        }

        private void LogNotificationReceived(int serviceId, int methodId, string? name, int payloadBytes, string? snapshot)
        {
            const string template = "RPC notification received {RpcMethod} serviceId={ServiceId} methodId={MethodId} payloadBytes={PayloadBytes}";
            if (snapshot is not null)
                _payloadLogger!.Trace(template + " payload={Payload}", ResolveName(name, serviceId, methodId), serviceId, methodId, payloadBytes, snapshot);
            else if (_requestLogger.IsEnabled(LogLevel.Trace))
                _requestLogger.LogTrace(template + ".", ResolveName(name, serviceId, methodId), serviceId, methodId, payloadBytes);
        }

        private async Task ProcessPushAsync(RpcPushFrame push)
        {
            using (push)
            {
                if (!_notificationHandlers.TryGetValue((push.ServiceId, push.MethodId), out var registration))
                {
                    _requestLogger.LogWarning(
                        "RPC notification unhandled serviceId={ServiceId} methodId={MethodId} payloadBytes={PayloadBytes}.",
                        push.ServiceId,
                        push.MethodId,
                        push.Payload.Length);
                    NotifyDiagnosticObservers(
                        UnhandledNotificationReceived,
                        new RpcUnhandledNotificationContext(
                            push.ServiceId,
                            push.MethodId,
                            push.Payload.Length),
                        nameof(UnhandledNotificationReceived),
                        push.ServiceId,
                        push.MethodId);
                    return;
                }

                try
                {
                    await registration.Handler(push.Payload.Memory);
                }
                catch (Exception ex)
                {
                    _requestLogger.LogError(
                        ex,
                        "RPC notification handler failed {RpcMethod} serviceId={ServiceId} methodId={MethodId}.",
                        ResolveName(registration.DisplayName, push.ServiceId, push.MethodId),
                        push.ServiceId,
                        push.MethodId);
                    NotifyDiagnosticObservers(
                        NotificationHandlerException,
                        new RpcNotificationHandlerExceptionContext(
                            push.ServiceId,
                            push.MethodId,
                            registration.PayloadType,
                            ex),
                        nameof(NotificationHandlerException),
                        push.ServiceId,
                        push.MethodId);
                }
            }
        }

        private async Task KeepAliveLoopAsync()
        {
            try
            {
                await _connection.RunKeepAliveAsync(
                    "RPC keepalive timed out.", StopConnection, _cts.Token).ConfigureAwait(_scheduler.IsSingleThreaded);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception error) { StopConnection(error); }
            finally { StopConnection(); }
        }

        private ValueTask SendFrameAsyncSerialized(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            return _connection.SendAsync(frame, ct);
        }

        private void NotifyDiagnosticObservers<TContext>(
            Action<TContext>? observers,
            TContext context,
            string eventName,
            int serviceId,
            int methodId)
        {
            if (observers is null)
                return;

            foreach (Action<TContext> observer in observers.GetInvocationList())
            {
                try
                {
                    observer(context);
                }
                catch (Exception ex)
                {
                    _requestLogger.LogError(
                        ex,
                        "RPC notification diagnostic subscriber failed event={DiagnosticEvent} serviceId={ServiceId} methodId={MethodId}.",
                        eventName,
                        serviceId,
                        methodId);
                }
            }
        }

        private bool TrackNotificationEnqueued(
            RpcPushFrame push,
            out long queuedCount,
            out long queuedBytes)
        {
            queuedCount = Interlocked.Increment(ref _queuedNotificationCount);
            queuedBytes = Interlocked.Add(
                ref _queuedNotificationBytes,
                push.EncodedLength);
            var countThreshold = _nextNotificationQueueCountWarning;
            var bytesThreshold = _nextNotificationQueueBytesWarning;
            var crossedCount = queuedCount >= countThreshold;
            var crossedBytes = queuedBytes >= bytesThreshold;
            if (!crossedCount && !crossedBytes)
            {
                return false;
            }

            if (crossedCount)
            {
                _nextNotificationQueueCountWarning =
                    NextWarningThreshold(countThreshold);
            }

            if (crossedBytes)
            {
                _nextNotificationQueueBytesWarning =
                    NextWarningThreshold(bytesThreshold);
            }

            return true;
        }

        private void LogNotificationBacklog(
            RpcPushFrame push,
            long queuedCount,
            long queuedBytes)
        {
            _requestLogger.LogWarning(
                "RPC notification backlog reached a new high-water threshold: {QueuedNotifications} queued notifications and {QueuedBytes} queued wire bytes after serviceId={ServiceId} methodId={MethodId}. The receive queue remains unbounded and no notification was dropped.",
                queuedCount,
                queuedBytes,
                push.ServiceId,
                push.MethodId);
        }

        private void TrackNotificationDequeued(RpcPushFrame push)
        {
            Interlocked.Decrement(ref _queuedNotificationCount);
            Interlocked.Add(ref _queuedNotificationBytes, -push.EncodedLength);
        }

        private static long NextWarningThreshold(long current)
        {
            return current > long.MaxValue / 2
                ? long.MaxValue
                : current * 2;
        }

        private static TimeSpan GetElapsedTime(long startedAt)
        {
            var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
            return TimeSpan.FromSeconds(
                elapsedTicks / (double)Stopwatch.Frequency);
        }

        private void StopConnection(Exception? error = null)
        {
            error = _connection.TerminalWriteFailure ?? error;
            if (error is not null)
                Interlocked.CompareExchange(ref _disconnectReason, error, null);
            bool cancel;
            lock (_lifecycleGate)
            {
                cancel = !_sendsStopped;
                _sendsStopped = true;
                if (_connectionState != RpcClientConnectionState.Disposed)
                    SetConnectionState(RpcClientConnectionState.Stopped);
                if (_activeSends == 0) _sendsCompleted.TrySetResult(true);
            }
            // Exactly one caller owns cancellation. Other stop paths must not
            // mistake IsCancellationRequested for callbacks having completed.
            if (!cancel) return;
            try { _cts.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (Exception failure)
            {
                _cancellationError = failure;
                Interlocked.CompareExchange(ref _disconnectReason, failure, null);
            }
            finally { _cancellationCompleted.TrySetResult(true); }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(RpcClientRuntime));
        }

        // Called under _lifecycleGate. Snapshot subscribers at publication and dispatch independently
        // of message draining so a paused callback context cannot hide a stopped connection.
        private void SetConnectionState(RpcClientConnectionState state)
        {
            if (_connectionState == state) return;
            var change = new RpcClientConnectionStateChange(_connectionState, state);
            _connectionState = state;
            var observers = ConnectionStateChanged;
            if (observers is null) return;
            _stateChanges.Enqueue((change, observers));
            if (_stateChangesDispatching) return;
            _stateChangesDispatching = true;
            _scheduler.Post(DispatchStateChanges);
        }

        private void DispatchStateChanges()
        {
            while (true)
            {
                (RpcClientConnectionStateChange Change, Action<RpcClientConnectionStateChange> Observers) notification;
                lock (_lifecycleGate)
                {
                    if (_stateChanges.Count == 0) { _stateChangesDispatching = false; return; }
                    notification = _stateChanges.Dequeue();
                }
                foreach (Action<RpcClientConnectionStateChange> observer in notification.Observers.GetInvocationList())
                {
                    try { observer(notification.Change); }
                    catch (Exception ex)
                    {
                        _requestLogger.LogError(ex, "RPC connection state subscriber failed for {PreviousState} -> {CurrentState}.",
                            notification.Change.PreviousState, notification.Change.CurrentState);
                    }
                }
            }
        }

        private static string ResolveName(string? name, int serviceId, int methodId) =>
            string.IsNullOrWhiteSpace(name) ? $"{serviceId}:{methodId}" : name!;

        private void LogRequestCompleted(
            uint requestId,
            int serviceId,
            int methodId,
            RpcStatus status,
            TimeSpan elapsed,
            string? errorMessage, string? rpcMethod, string? snapshot)
        {
            if (snapshot is not null)
            {
                _payloadLogger!.Trace("RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} elapsedMs={ElapsedMs} payload={Payload}",
                    ResolveName(rpcMethod, serviceId, methodId), requestId, status, serviceId, methodId, elapsed.TotalMilliseconds, snapshot);
                return;
            }
            if (status == RpcStatus.Ok)
            {
                if (!_requestLogger.IsEnabled(LogLevel.Trace)) return;
                _requestLogger.LogTrace(
                    "RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} elapsedMs={ElapsedMs}.",
                    ResolveName(rpcMethod, serviceId, methodId),
                    requestId,
                    status,
                    serviceId,
                    methodId,
                    elapsed.TotalMilliseconds);
                return;
            }

            _requestLogger.LogWarning(
                "RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} elapsedMs={ElapsedMs} error={ErrorMessage}",
                ResolveName(rpcMethod, serviceId, methodId),
                requestId,
                status,
                serviceId,
                methodId,
                elapsed.TotalMilliseconds,
                errorMessage);
        }

        private sealed class RegisteredNotificationHandler
        {
            public RegisteredNotificationHandler(Type payloadType, RpcNotificationPayloadHandler handler, string? displayName = null)
            {
                DisplayName = displayName;
                PayloadType = payloadType;
                Handler = handler;
            }

            public string? DisplayName { get; }
            public Type PayloadType { get; }

            public RpcNotificationPayloadHandler Handler { get; }
        }
    }
}
