# RPC

## Responsibilities and layers

Lakona.Rpc connects server and client code through shared service interfaces,
notification contracts and DTOs. Numeric service, method and notification IDs
identify operations on the wire and remain stable once published. Business
outcomes such as login rejection belong in reply DTOs. Framework outcomes such
as overload or a missing method use `RpcStatus`. See the
[wire protocol](wire-protocol-v1.md) and [status model](status-error-model.md).

`Lakona.Rpc.Analyzers` generates client facades, server binders, notification
binders and method metadata from those contracts. The client runtime owns
pending calls and message dispatch. The server host owns connection admission,
and each accepted Session owns its request processing and connection-scoped
services. See [source generation](source-generation.md) and the
[public API boundaries](public-api-boundaries.md).

### Transport and serializer are replaceable

`ITransport` carries complete frames, `IRpcConnectionAcceptor` supplies incoming
connections, and `IRpcSerializer` encodes and decodes DTOs. A serializer writes
payload bytes synchronously to the supplied `IBufferWriter<byte>`. The runtime
owns that writer throughout the call and completes the envelope. Callers that
need a standalone payload frame can use `SerializeFrame`. Transport
implementers should follow the [transport contract](transport-contract.md).

## Call path and message ordering

A generated client encodes a request with its request ID and submits it to the
connection writer. The caller can await its `ValueTask` while the send is in
progress. The server dispatches the request through its registry and publishes
a response. The client matches the response to the pending call by request ID.
Each connection serializes writes from application and keepalive traffic.
Send completion and queued cancellation follow the
[transport contract](transport-contract.md#responsibility-boundary).

### Server request dispatch

Generated typed binders and raw handlers register with `RpcServiceRegistry`.
Duplicate method IDs within a service are rejected. Both paths share request
admission, response publication, logging and frame ownership. Registrations
handle typed payloads or supply a raw codec for framework control protocols.

Each Session admits request starts in FIFO order. Admission gates run in that
order and fail closed. Once a service method yields, another admitted request
can start within the concurrency budget. Independent requests can complete and
respond in a different order. Gate rejections, missing routes and handler
results use the same response path. After a rejection or missing route starts
its write, the next admission can run if a concurrency slot is free. The first
request still occupies its own slot and budget until the write ends. A full
budget still blocks further reads while sending the overload response.
Handler errors are translated before
sending, so a failed response write ends the Session without a second reply.
See [error mapping](status-error-model.md#implementation-mapping) and
[request telemetry](../observability.md#instrumentation-scopes).

Each request that passes through admission gates carries that exact gate
context into its response publication scope. Framework integrations can
associate request metadata by object identity. Concurrent requests to the
same method on one connection still have distinct contexts. The scope opens
at handler entry and closes before delivery waits. Gates cannot register
work for the handler's response. See the [Game notification ordering rules](../session.md#notification-and-response-publication-order).

Admission is provisional until handler entry. The dispatcher rechecks Session
cancellation around each asynchronous gate and before invoking the registered
handler. Typed registrations also check after decoding and before and after
service activation. A late allow cannot start a new business call after
cancellation has been observed. Cancellation after entry is cooperative.
Abandoning a client wait does not cancel the remote Session or undo a write.

### Ordered message entry

On the client, responses and pushes enter one FIFO. The dispatcher starts one
synchronous segment at a time. A synchronous handler holds up later entries.
Once a handler yields, the next message can enter, so a push handler can await
another RPC on the same connection. A post racing the serial dispatcher's
transition to idle must still be processed, with only one consumer active.

The runtime binds the synchronization context at startup or supplies a serial
context. Generated Game clients retain the binding across reconnects. For an
already-awaited native RPC on that context, push entry and the caller's first
synchronous continuation after the response follow wire order, for example
`P1, P2, R, P3, P4`. A deferred await, conversion to Task, async wrapper or
context switch puts the continuation outside that guarantee. Cancellation,
timeout and disconnect can complete a call independently of incoming frames.
Duplicate and orphan responses never invoke user code.

### Client notification queue

A slow notification handler can delay dispatch while the receive loop continues
accepting responses and pushes. The client keeps queued notifications and
allows the queue to grow. It warns at increasing high-water marks for message
count or retained wire bytes, starting at 256 notifications or 1 MiB.
See the [queue memory and latency tradeoff](../performance.md#client-notification-queue).

### Callback is part of the contract

Each service declares its server-to-client push contract through a
[notification contract association](source-generation.md#notification-contract-association).
Missing handlers raise `UnhandledNotificationReceived`. Handler failures raise
`NotificationHandlerException` and leave the connection active. Each diagnostic
subscriber runs independently. The client logs subscriber failures and
continues delivery.

Game owns reliable push sequencing, receive cursors and replay above RPC.
The RPC client exposes `HasDiscardedNotifications` to the Game runtime so a
forced shutdown cannot silently skip queued callbacks during recovery.
Game handlers publish notification intent through Game session APIs. A
response may need to wait for earlier notification publications before entering
the connection writer. See the [publication barrier](../session.md#notification-and-response-publication-order)
and [reliable push and resume](../session.md#reliable-push-and-resume).

## Frame ownership

| Boundary | Ownership rule |
| --- | --- |
| Encoding | The runtime reserves the envelope header and the serializer writes into the final frame. Raw handlers can also write directly into an envelope-owned buffer. |
| Sending | The sender keeps frame memory valid until the transport operation completes, including after cancellation is requested. See the [transport responsibility boundary](transport-contract.md#responsibility-boundary). |
| Decoding | Decoders borrow the input and validate the whole envelope before retaining payload or metadata slices. Rejection leaves the input with its caller and retains no new lease. |
| Slicing | Each non-empty `TransportFrame` handle owns one lease. A slice can outlive its parent. Disposing a handle releases it once, and further access through it throws `ObjectDisposedException`. Other handles remain valid. `TransportFrame.Empty` owns no buffer and is reusable. |
| Publishing a response | The dispatcher owns the encoded response while notification publications drain and through the send. It releases the frame on success, cancellation or failure at either step. |
| Receiving a response | The pending-call owner transfers a matched response to its caller and immediately disposes an unmatched or late response. |

Frame size limits apply before a complete payload is available. A length prefix
alone must not trigger a payload-sized allocation. See [resource limits](wire-protocol-v1.md#resource-limits)
and the [performance guidance](../performance.md).

## Single-threaded client scheduling

A transport can supply a `RpcClientScheduler` through `IRpcScheduledTransport`.
`TransformingTransport` forwards the same scheduler when compression or
encryption is enabled. The default scheduler uses the thread pool and CLR
timers. The presence of a UI synchronization context alone never switches
scheduling policy. Each connection selects its own scheduler.

The Unity WebSocket bridge registers a posting context and a persistent
player-loop driver before scene load. Start operations from the player thread.
The scheduler posts loop startup and state notifications so callbacks cannot
join the loop or lock that scheduled them. It captures the player context for
asynchronous work, including channel readiness and keepalive writes. A push
following a response in the same batch is posted behind the waiting caller's
continuation to preserve ordered entry.

The player ticks monotonic deadlines independently of game time scaling.
A suspended player cannot execute callbacks until it resumes. The first
tick then processes elapsed deadlines. If a cancellation callback throws,
the same tick continues processing due deadlines on the owning loop,
then reports the callback failures as an `AggregateException` to the host.
`RpcClientOptions.ConnectTimeout`
defaults to eight seconds for this host and infinite elsewhere. It applies to
transport startup. Expiry cancels the transport and reports `TimeoutException`;
caller cancellation remains cancellation. Transports must honor cancellation.
See [Game heartbeat](../session.md#framework-heartbeat) for Game connections.

## Client lifetime

`RpcClientRuntime.ConnectionState` exposes `Created`, `Connecting`, `Connected`,
`Stopped` and `Disposed`. `Connected` means transport initialization completed
and RPC loops started. Game handshake and login complete separately. A failed
or canceled startup reaches `Stopped` and may be retried if the transport
supports it. After an established connection ends, reconnect with a fresh
runtime and transport.

`ConnectionStateChanged` reports previous and current state once per transition,
in order on the thread pool or the single-threaded host loop. Subscribe before startup and read the property
for initial state. Delivery captures subscribers at transition time, runs
outside runtime locks and isolates subscriber exceptions. The property can
advance before a callback runs. UI subscribers marshal to their main thread.
The generated client forwards these changes. Game uses the stopped state for
early visibility and the terminal event to start disconnect recovery.
See [Game client lifecycle](../session.md#game-client-lifecycle).

- **Connection termination.** The client publishes `Stopped` when it closes
  send admission. It cancels admitted writes, joins receive and keepalive,
  dispatches already-received messages in order, and fails remaining calls.
  Admitted sends, including those using the default token, finish and release
  their frames before `Disconnected` or transport disposal. The first terminal
  I/O failure remains the disconnect reason. `Disconnected` has no ordering
  guarantee relative to asynchronous state-change callbacks.
  Subscribers run in registration order. A throwing subscriber or logging
  provider cannot suppress the next subscriber or change the disconnect reason.
- **Caller cancellation.** Canceling one call ends that caller's wait. Work
  accepted by the peer may still complete. A transport may treat cancellation
  during an active write as terminal.
- **Explicit disposal.** The client publishes `Disposed` immediately, closes
  intake and dispatch, cancels pending calls, and joins startup and active I/O.
  Late startup completion cannot start loops or restore a live state. A running
  business handler retains its frame until it exits and can itself await
  disposal. Queued callbacks are canceled. Await `DisposeAsync` asynchronously
  on engine threads. Concurrent disposals share the same result. A throwing
  cancellation callback still permits cleanup of every owned resource, and
  disposal reports cancellation and cleanup failures together.

## Host and Session lifetime

### Connection and request admission

The application maps process signals to the cancellation token passed to
`RpcServerHost.RunAsync`. The bounded acceptor owns each accepted connection
until handoff. The host reserves an active slot before constructing a Session
and closes new connections when capacity is exhausted. Session admission gates
can supply lifetime tokens and leases. A rejected connection releases its
transport and acquired leases without a Session lifecycle notification.

An admitted Session takes ownership of its transport. Game handshake policy
runs above this admission boundary, including for KCP connections. Within the
Session, active and queued requests share a finite budget. When it is full,
the receive loop waits for the `Overloaded` response before reading again.

### Session completion

The Session owns its receive loop, keepalive work, in-flight requests and
notification writes, including sends from a channel retained after a request.
Connection-scoped service activation publishes one instance per registration.
The Session releases factory-created services after requests and writes finish.
Explicitly bound singleton instances remain caller-owned.

- **Notifications.** Typed and raw sends acquire permission before encoding or
  inspecting the payload. Each send observes both the publisher's cancellation
  and the connection lifetime. Caller cancellation affects only that send.
  Shutdown closes admission, cancels queued and active writes and waits for the
  actual send to return before releasing its frame. Forced abort may interrupt
  the transport first. It still leaves the write and frame with the Session
  until the operation exits. Synchronous notifications keep waiting for their
  send result. A channel retained across a disconnect cannot publish into a
  later connection.
- **Peer disconnect.** EOF or a terminal receive error cancels Session work.
  Even if a cancellation callback throws, the Session drains requests before
  releasing scoped services. A prior I/O error remains the disconnect reason
  and an additional callback failure is logged. On EOF alone, a failing
  callback supplies the terminal error.
- **Response write failure.** The Session records the write error and aborts
  its owned transport so pending I/O can end. The handler may already have
  applied its business changes. The application decides whether to retry.
- **Keepalive.** On either endpoint, the probe deadline starts before the Ping
  enters the shared writer. Any inbound frame ends the probe. At most one Ping
  write is queued or active. A later period of silence gets a new deadline even
  if that write is still pending. Timeout records the reason and cancels I/O.
  The keepalive loop joins its send before releasing the frame, and the Session
  joins keepalive before releasing scoped state.

The host returns admission leases and the active slot after Session cleanup.
The host's terminal observation point is `OnSessionDisconnectedAsync`: its
contract places it after Session work, transport release and admission release.
The start notification precedes transport initialization. If initialization
fails before the receive loop starts, the disconnect observer receives that
original error even if cleanup also fails. Normal EOF and requested shutdown
without a prior failure carry no disconnect error.

### Host shutdown

The listener reports an unexpected accept failure and its original exception
through `OnListenerFailed` before disposal and Session drain. The first accept
can fail before `OnListeningAsync`. The host still owns buffered connections
and Session cleanup. After cleanup, `RunAsync` propagates the original listener
error even if the observer requested shutdown. An accept cancellation or
closed channel is a normal stop only when shutdown was already requested.

1. The host stops admission and disposes the acceptor. It then starts a
   shared Session shutdown deadline, configured by `UseShutdownTimeout`
   (default 15 seconds). It cancels Sessions asynchronously and waits for both
   cancellation callbacks and connection tasks, even if every Session has left
   the active set.
2. If the deadline expires, the host aborts active transports to wake I/O.
   Waiting for those aborts has a separate window of the same duration.
   A forced abort can begin transport disposal while requests drain. All
   callers join that single disposal and observe its success or failure.
   Even if the host has already returned, the Session keeps its admission
   leases and active slot until disposal exits. A failure is logged and
   cleanup continues without starting a second disposal.
   Shutdown reports `RpcServerShutdownTimeoutException`. When a listener
   failure already explains shutdown, the host preserves that failure and
   logs the additional cleanup error.
3. The host continues observing unfinished callbacks and cleanup after a
   timeout. A handler that ignores cancellation keeps its scoped service until
   it exits. Late completion follows normal resource ownership. The host
   disposes its Session cancellation source after callbacks and connection
   tasks finish. Callback failures surface after cleanup or are logged when
   preserving an earlier host error. The application owns the final process
   termination policy.
