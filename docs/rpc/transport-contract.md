# RPC Transport Contract

`ITransport` carries complete frames on one connection. The RPC runtime
serializes outgoing writes and supplies one receiver. A transport can
choose its own framing, buffering, and exception types as long as it
honors the memory, cancellation, and shutdown rules below. There is no
required base class.

For a specific implementation, see [TCP](#tcp), [KCP](#kcp),
[WebSocket](#websocket), or [Loopback](#loopback).

## Responsibility Boundary

| Operation | Caller / RPC runtime responsibility | Transport responsibility |
| --- | --- | --- |
| Initialization | Await `ConnectAsync` before starting frame I/O. Serialize initialization attempts | Establish an outbound connection or initialize an accepted connection. Repeated initialization of an already initialized live connection is harmless |
| Concurrency | At most one send and one receive at a time per instance | Support one send concurrently with one receive. Concurrent sends or concurrent receives are not required |
| Sending | Keep the input memory valid until the returned operation completes, including failure or cancellation | Borrow the memory only for that operation. Retain any asynchronously needed bytes in transport-owned storage |
| Receiving | Dispose each returned `TransportFrame` after use | Return a complete owned frame. Keep framing and partial input internal |
| Cancellation | Pass a lifetime token to operations that can wait. Observe their completion | End pending waits when cancellation is requested. Clean up resources acquired by failed initialization |
| Normal shutdown | Stop admitting work, cancel and join outstanding operations, then dispose the owned transport | Release owned resources. Sequential repeated disposal is safe |
| Abort | A server host may dispose a transport to break stalled I/O during bounded shutdown | Cause pending I/O to terminate without retaining resources indefinitely. Callers must still observe the pending tasks |
| Reconnection | Create a new transport for a new connection | No common guarantee of reuse after failed initialization, terminal I/O failure, or disposal |

### The Shared Connection Writer

`RpcConnectionChannel` serializes writes from requests, responses, notifications,
and keepalive. If cancellation wins before the writer claims a queued frame,
the sender removes that entry immediately and completes its send as canceled.
The remaining frames keep their FIFO order even while an earlier write stalls.
The shared sender admits at most 128 MiB and 65,536 frames per connection,
including the active write. Exhaustion fails the new send with
`InvalidOperationException` before enqueueing. It does not move retained buffers
into an unbounded waiting list. Completion, queued cancellation, and disposal
release their reservations.

Client and Session receive loops supply the single reader. A
custom caller bypassing those owners must provide the same serialization.
Repeated initialization is not permission to race two `ConnectAsync` calls or to
race initialization with disposal. The connection owner coordinates concurrent
disposal calls. An active write borrows its input until the operation completes,
including when cancellation has been requested. For the ordering of admitted
sends, disconnect events and runtime disposal, see [client lifetime](architecture.md#client-lifetime).

The host can abort stalled I/O during [bounded shutdown](architecture.md#host-shutdown).
A deadline alone cannot force an arbitrary third-party implementation
to release its resources.

## Completion, Cancellation, and Connection State

Await `RpcClientRuntime.StartAsync` before calling a method. A call in
`Created` or `Connecting` throws `InvalidOperationException` before reserving
an ID, encoding or entering the transport, even for a preconnected endpoint.
Move any early calls in existing wrappers after startup completes.

A failed request write while the transport still reports a usable connection
fails that call. When a failed write also reports `IsConnected == false`, the
serialized writer stops entering the transport for later frames. The client
uses its normal shutdown and response drain, preserving the first terminal
reason. A transport that cannot guarantee frame boundaries after a partial
write must mark itself disconnected before reporting the failure. No request
is retried automatically.

A successful send means the implementation has accepted the complete frame and
no longer borrows the caller's memory. It does not prove peer receipt or RPC
execution. Transports may buffer data or retransmit it after the send completes.

Cancellation is cooperative and may race completion. A synchronous operation or
an already buffered receive can finish before observing cancellation. Cancellation
must release a pending wait, but it does not prove that no bytes were sent, roll
back a partially transmitted frame, or guarantee that the connection is reusable.
Do not retry a business operation merely because its transport operation was
canceled. RPC request outcomes and business retry policy belong above transport.

`IsConnected` reports locally known state. It cannot verify peer liveness
or guarantee the next I/O. An accepted transport may already report
connected before initialization. Remote closure can appear as an empty
frame or an I/O or connection exception. Handle both. Exact exceptions
and ordering relative to cancellation and disposal vary by transport.
Never send an empty application frame. RPC treats an empty received
frame as a terminal signal.

## Official Transport Behavior

| Transport | Initialization | Termination and progress |
| --- | --- | --- |
| [TCP](#tcp) | The client connects. The server initializes framing on an accepted socket. | EOF surfaces as `IOException`. An interrupted frame write ends the connection. |
| [KCP](#kcp) | The client runs a bounded UDP handshake. The listener may initialize the accepted side. | UDP has no peer-close signal. Use RPC keepalive or the Game heartbeat to detect silence. |
| [WebSocket](#websocket) | The client connects. The server uses the accepted socket. | Managed sockets report remote close as `IOException`. The Unity bridge requests close and detaches callbacks without waiting. |
| [Loopback](#loopback) | Each endpoint activates one side of a shared pair. | Closing either endpoint closes the pair and wakes both directions. |

TCP, KCP, and WebSocket prefix the transport frame body with its byte
length as an unsigned four-byte big-endian integer. The prefix sits
outside the [RPC envelope and transport byte limits](wire-protocol-v1.md#resource-limits).

### TCP

A TCP read can contain less than a header, a partial body, or several
frames. The reader validates the declared length as soon as the four
prefix bytes are available. It leaves partial data buffered. Once a
whole body arrives, it copies that body into an owned `TransportFrame`
before advancing the pipe. A complete buffered successor can be consumed
without waiting for another socket read.

TCP checks cancellation before staging the length prefix. A canceled queued
send or a pre-canceled write leaves the stream usable. Once a frame is being
written, an interrupted or incomplete flush makes that connection terminal.
The transport closes the stream before another frame can be written, wakes
the other I/O direction and preserves the cause for the connection owner.
Disposal joins active I/O before completing the pipes. Reconnect with a
fresh transport. A complete request may already have reached the peer.

The framing owner records the first terminal cause and closes the stream
to wake pending I/O. It waits for active operations to leave before
completing the reader and writer. Cleanup does not flush an interrupted
frame again. `TcpClient.Connected` reflects local state only. Never depend
on a disposed client creating another socket.

### KCP

#### Bootstrap and Connection Identity

KCP client bootstrap is finite even when callers do not supply a cancellation
token. One connection attempt owns a ten-second deadline and retransmits the
same conversation request every 250 milliseconds until a matching response
arrives. Pending-capacity exhaustion returns a fixed, low-cardinality
`ServerBusy` rejection without creating a transport or RPC Session. A lost
request or response falls back to bounded retransmission and ultimately a
`TimeoutException`. Explicit rejection surfaces as
`KcpConnectionRejectedException`, and caller cancellation as
`OperationCanceledException`. Transport rejection does not represent RPC Session admission or Game Session recovery.

One KCP transport connection is identified by remote UDP address, remote UDP
port, and conversation id together. The listener uses that complete identity
for handshake deduplication, KCP datagram routing, failure containment, and
cleanup. Repeated handshakes for the same identity are idempotent. A reused
endpoint with a new conversation id creates a separate RPC
Session within the existing pending and active connection limits. It never
replaces or terminates another conversation. Whether the new RPC Session
recovers an existing Game Session remains a Lakona.Game decision.

#### Options and Protocol Windows

`KcpTransportOptions` is the shared client/listener/acceptor configuration API.
Existing constructors remain supported. Options are validated and copied at
construction, before socket startup. Changing the original object does not
change a connection or future sessions accepted by that listener. Peers configure
their own endpoints independently. Settings are not negotiated on the wire.

| Option | Default | Accepted values |
| --- | --- | --- |
| `UpdateIntervalMilliseconds` | 20 | 10–5000 milliseconds |
| `SendWindowSize` | 128 | 1–512 segments |
| `ReceiveWindowSize` | 128 | 128–65535 segments |
| `NoDelay` | false | Enables shorter retransmission timeouts when true |
| `FastResend` | 0 | Nonnegative ACK-skip threshold. 0 disables fast retransmission |
| `CongestionControl` | true | Disabling congestion control is an explicit deployment choice |

```csharp
var options = new KcpTransportOptions { UpdateIntervalMilliseconds = 20, SendWindowSize = 128 };
var client = new KcpTransport("127.0.0.1", 20000, options);
var acceptor = new KcpConnectionAcceptor(20000, "0.0.0.0",
    RpcConnectionAdmissionDefaults.MaxPendingAcceptedConnections, options);
```

The previous library defaults can be selected with interval 100 and send window
32. The other defaults are unchanged. MTU remains 1400, message mode remains
enabled, and the 512-segment pending budget remains fixed. The receive-window
minimum exceeds the fragments in a 64 KiB chunk. Exposing MTU or smaller receive
windows independently could prevent a complete KCP message from being received.
Larger receive windows permit more per-connection buffering. These settings do
not change RPC frame limits or request/heartbeat deadlines.

#### Chunking and Send Backpressure

KCP remains in message mode. Each RPC frame has one length prefix and is written
as ordered KCP messages of at most 64 KiB. Existing frame accumulation reconstructs
the original frame without a new wire protocol. Only the first chunk is packed
with the length prefix. Subsequent chunks are submitted from the original frame.
Small frames still use one KCP Send. KCP retains its own reliable segment copies.
Sending still involves copying each segment. Every KCP Send return value must
match the submitted chunk length. The normal 64 MiB decoded RPC envelope limit
still applies, with the existing transport-security overhead allowance.

One connection admits at most 512 queued or unacknowledged KCP segments (about
688 KiB of segment payload at the fixed default MTU). A full budget suspends the
single writer until datagram input advances acknowledgements. No unbounded queue
of waiting transport writes is created. Cancellation before any chunk is accepted
preserves the connection. Failure or cancellation after partial submission makes
it terminal. Disposal and protocol failure wake both pending readers and writers.
A completed send means full transport acceptance, not peer receipt.

Capacity and receive-data notifications coalesce to one pending semaphore
signal. Producers check and release under the connection's KCP lock. Consumers
only remove a signal and recheck protocol or terminal state. Ordinary repeated
notifications must not allocate `SemaphoreFullException` as control flow.
Cancellation and shutdown must still wake pending work.

Large frames remain ordered on the same connection and can delay later RPCs,
notifications and heartbeats. RPC keepalive observes complete inbound frames.
KCP ACK progress alone cannot prove application-level liveness. Configure request/heartbeat
deadlines for the supported payload sizes and link speeds. Chunking does not
introduce frame multiplexing or guarantee a particular transfer rate.

#### Receive Windows and Peer Loss

The client owns a continuous UDP receive loop so ACKs progress independently of
application reads, including during a send-only upload. Both client and server
leave application bytes in KCP's bounded receive window until `ReceiveFrameAsync`
drains them into the length-prefixed accumulator. Application receive cancellation
does not stop the UDP loop. Client disposal closes the socket, joins that loop,
and only then releases KCP state.

The KCP server listener accepts UDP datagrams up to 2,048 bytes. It discards
larger datagrams in full and continues receiving traffic for all connections.
This limit applies to each datagram before handshake or KCP packet processing.

The KCP server listener shares one UDP receive loop across connections, but it
must not eagerly drain decoded KCP messages into a separate application frame
queue. Datagram input remains in KCP's bounded per-connection receive window
until that connection's `ReceiveFrameAsync` caller requests the next frame. A
slow RPC Session therefore closes its advertised KCP receive window without
blocking the shared listener, retaining an unbounded number of decoded frames,
or delaying unrelated connections. The listener also does not invoke arbitrary
application admission while receiving datagrams, so new handshakes cannot hold
up traffic for established connections.

On Windows, the listener disables `SIO_UDP_CONNRESET` on its shared UDP socket.
An ICMP Port Unreachable response from a departed peer must leave existing
connections and new handshakes working. Use RPC keepalive for standalone connections and the
[Game heartbeat](../session.md#framework-heartbeat) for Game connections.

#### Update Scheduling and Failure Isolation

The shared KCP timer and its scheduled updates run independently of the
execution context that created the first connection. Disposing a registration
does not require keeping that caller's logging or tracing scope alive.

KCP update scheduling follows the protocol's `Check` deadline instead of
unconditionally queuing every connection on each scheduler scan. `Send`
submits the next deadline after its immediate update, while datagram input
invalidates the previous deadline and makes that connection due again. Each
registration remains isolated and non-overlapping, so a delayed update cannot
serialize unrelated connections behind it.

KCP background faults are terminal at their smallest owner. An unexpected
listener receive-loop failure closes the listener's accept boundary with the
original cause so endpoint supervision can stop cleanly. A scheduled update
failure removes only that connection's registration, transitions its transport
to disconnected, and wakes pending receive work with the original cause.
Schedulers do not retry or log transport failures. RPC Session and host owners
provide the single diagnostic boundary.

### WebSocket

#### Unity JavaScript bridge

The WebSocket NuGet package includes a Unity-only assembly and JavaScript
plugin under `unity/`. NuGetForUnity extracts them alongside the managed
libraries. The bridge adapts the WebGL backend from
[UnityWebSocket 2.8.6](https://github.com/psygames/UnityWebSocket/tree/369f2a56f68e7a133d3d1acfdc26d4693cd74497)
under its MIT license. Keeping the Unity references in that assembly lets the
Editor, native players, Godot and .NET servers use the existing managed
libraries without loading UnityEngine.

In WebGL and compatible mini-game players, a before-scene-load hook registers
the client factory. Construct `WsTransport` in `Awake` or later. Calls enter
the player thread before interacting with JavaScript. The host must expose a
global `WebSocket` with binary ArrayBuffer messages. A host exposing only a
proprietary socket API needs a platform adapter. The bridge passes
`Uri.AbsoluteUri` to the host, omitting default ports such as `:443` for WSS.
Connection completes on open. A successful send means the host accepted the
binary message. The plugin also supplies the connection's
[single-threaded scheduler](architecture.md#single-threaded-client-scheduling).
A custom transport decorator must forward `IRpcScheduledTransport.Scheduler`
to preserve this choice.

The bridge uses the same length prefix and drains complete frames before
reporting peer closure. Each incoming JavaScript message and the combined
queued and partial frame bytes are bounded by
`RpcProtocolLimits.DefaultMaxLengthPrefixedFrameSize`. The queue holds at
most 4096 complete frames. Overflow, malformed input or a rejected send
terminates the connection. Disposal releases queued frames, detaches the
socket and wakes pending operations without waiting for a close callback.
When an adapter rejects or ignores close during the opening handshake,
the bridge retries once on a late open. This cleanup acts only on the
original socket, even if another connection has reused its managed ID.
The adapter must support closing an open socket. Releasing a managed
handle cannot guarantee that a broken host has freed its native resources.

#### .NET sockets

The managed implementation can abort a socket when I/O is canceled.
RPC frame boundaries are independent of WebSocket message and receive boundaries.
Each receive drains a complete buffered RPC frame before requesting more socket
input. Coalesced frames therefore progress even when the peer sends nothing else
or closes afterward. A trailing partial prefix or payload waits for more input.
Socket reads are capped by the accumulator's remaining capacity. A maximum-sized
legal frame is drained before its successor can exceed that buffer budget, even
when both share a WebSocket message. The per-frame size limit remains unchanged.
Already buffered frames may complete before cancellation is observed, as allowed
by the transport contract. They do not bypass disposal's receive admission gate.

Client and accepted-server transports share a framing owner which closes receive
admission when disposal begins. An active receive is aborted and allowed to exit
before its partial-frame accumulator is cleared or the server's disposal callback
runs. Clearing cannot race an append or return the receive operation's pooled
socket buffer while it is still in use. A frame already completed by that receive
keeps its independent ownership, including any slices, after transport disposal.

With no active receive, disposal retains the close handshake with its one-second
timeout and abort fallback. A close handshake must not start a second receive
while an application receive is pending. Repeated disposal shares cleanup
completion, and an accepted transport invokes its disposal callback only once.

### Loopback

The Loopback transport models one connection pair with one shared lifecycle
owner. Each direction uses a bounded frame queue with wait-based backpressure.
Callers may select a smaller capacity for deterministic pressure tests.
Disposing either endpoint closes both directions, wakes pending I/O, rejects
new sends, and releases queued owned frames. Loopback must not report one peer
connected after the other peer has closed.

## Verification Boundary

`tests/Lakona.Rpc.Transport.Tests/TransportLifecycleContractTests.cs` applies the
same checks to TCP, WebSocket, KCP, and Loopback, including both ends where
applicable. Network transports use real local sockets. Loopback uses its bounded
in-memory queues.

| Contract | Evidence |
| --- | --- |
| Repeated live initialization and one-send/one-receive concurrency | Three bidirectional frame exchanges per transport. Each receive starts before the opposite send |
| Cancellation of a pending receive | Client and accepted-server cases for all four transports. Does not assert post-cancellation reuse |
| Normal and repeated disposal | Both endpoints disconnect after sequential disposal with no active I/O |
| Abort of an idle receive | Disposal ends the actual pending receive, accepting an empty frame or connection/cancellation exception |
| Connection cancellation and bounded bootstrap | `TcpTransportTests`, `KcpTransportTests`, and RPC `RpcClientLifecycleTests` |
| Send serialization and queued cancellation | RPC `RpcConnectionChannelTests` |
| KCP client receive-buffer lifetime | `KcpClientReceiveLifetimeTests` observes pool-return ordering on socket abort, continued protocol ownership during application cancellation, subsequent reception, and incoming frames racing disposal |
| Backpressure, owned queues, and failure isolation | Loopback tests in `Lakona.Rpc.Tests`, KCP transport and regression tests |

### WebSocket Coverage

`WebSocketReceiveLifetimeTests` verifies both ends with real sockets interrupted
during an 8 MiB partial transfer, with and without caller cancellation first. A
controlled socket additionally delays receive completion after abort to verify
cleanup ordering and the lifetime of a frame which completes during disposal.
`WebSocketBufferedReceiveTests` verifies coalesced frames, partial prefixes and
payloads, peer closure, cancellation and repeated disposal on both endpoints. A
controlled socket also proves buffered complete frames require no further read.

### Buffer Lifetime and Progress

The KCP client's UDP loop owns its pooled receive buffer until socket I/O ends.
Disposal closes the socket before returning that buffer. Input and KCP disposal
share a lock. `KcpLargeFrameTests` exercises 12 MiB transfers in both directions,
send-only ACK progress, following-frame integrity, bounded queues with a stalled
receiver, pre-send cancellation, partial-send cancellation, and disposal.
`KcpSignalTests` observes first-chance exceptions during repeated capacity
notifications. `TcpRpcProgressTests` checks unique requests and complete response
contents across concurrent bursts and idle transitions with real TCP sockets.
A bounded progress check cannot reproduce every intermittent stall.
These checks run on .NET 10. They do not replace Unity runtime or long-running
loss/reordering and throughput measurements.

A failing implementation still has to meet the ownership contract.
Distinguish what these tests cover from guarantees that need additional
platform or long-running verification.
