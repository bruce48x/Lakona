# Session Lifecycle

A player loses Wi-Fi during a match. When the connection closes,
its RPC Session ends. The Game Session can survive long enough to bind
a replacement connection. Whether the player keeps a seat in the
match is a decision for the game.

Lakona manages the binding, the recovery ticket, and the delivery history
for each Game Session. The game authenticates players and decides how
sessions relate to accounts, characters, rooms, and devices.

| Task | Start here |
| --- | --- |
| Establish a session after login | [Game Server API](#game-server-api) |
| Respond to a disconnect, resume, or expiry | [Hotfix Lifecycle Contract](#hotfix-lifecycle-contract) |
| Show connection status and recover a client | [Game Client Lifecycle](#game-client-lifecycle) |
| Decide when to reconnect or reload state | [Recovery Outcomes](#recovery-outcomes) |
| Notify a player and handle a full queue | [Publishing Notifications](#publishing-notifications) |
| Reason about missing or duplicate notifications | [Reliable Push and Resume](#reliable-push-and-resume) |
| End a session from the server | [Server-Initiated Termination](#server-initiated-termination) |

## Session Semantics

### Three Lifetimes

| Lifetime | Identity | Owner |
| --- | --- | --- |
| RPC Session | Connection ID for one accepted transport connection | RPC host |
| Game Session | Server-side `GameSessionKey` that can survive a connection change | Gateway process |
| Player Session | Game-defined grouping of one player's sessions and participation | Application |

A connection can complete the Game handshake and call a login service
before it has a Game Session. At most one active Game Session can bind
to that connection. A Game Session has at most one committed current
connection. It may also be unbound or temporarily disconnected.

`OwnerKey` is a game-supplied label for lookup, authorization, diagnostics,
or application indexes. Starting another session with the same label
does not invalidate the first. For example, one player can have a control
session and a separate realtime session. Only the game can decide that
losing one should end the other. See [domain terminology](../CONTEXT.md).

```mermaid
flowchart LR
    O["Business identity<br/>account, player, character, or device"]

    subgraph Business["Game-owned policy"]
        G["Player Session"]
    end

    subgraph Framework["Lakona-owned session infrastructure"]
        S1["GameSessionKey A"]
        S2["GameSessionKey B"]
        C1["RPC connection"]
        C2["RPC connection"]
        S1 -->|"zero or one current binding"| C1
        S2 -->|"zero or one current binding"| C2
    end

    O --> G
    G -->|"user-managed relationship"| S1
    G -->|"user-managed relationship"| S2
```

A transport endpoint configures a listener through `Lakona:Endpoints[]`.
It contributes to recovery eligibility, but creates no child identities
under a Game Session. Keep `GameSessionKey` on the server. Client code,
shared client RPC DTOs, and their MemoryPack formatters must never expose,
serialize, retain, or echo it.

### Session Transitions

```mermaid
stateDiagram-v2
    [*] --> Unbound: Create without a connection
    [*] --> Active: Create and acknowledge first binding
    Unbound --> Active: Acknowledge first binding
    Active --> Disconnected: Current connection lost
    Disconnected --> Active: Rebind and confirm recovery
    Disconnected --> Expired: Deadline reached and record reclaimed
    Active --> Terminal: Terminate
    Disconnected --> Terminal: Terminate
    Unbound --> Terminal: Terminate
    Terminal --> [*]: Remove now or after retention
    Expired --> [*]
```

The resume deadline ends eligibility even if cleanup has yet to run.
An explicit termination invalidates the session immediately. An
application can keep a terminal outcome briefly so a reconnecting client
learns why the session ended.

## Game Server API

### Establish a Session After Login

After authenticating a player, use `ILakonaGameServer` from a Hotfix
service to bind the session to the incoming connection. In the
[Godot chat example](../samples/Game.Godot.Chat/Server/Hotfix/Login/LoginService.cs),
the handler selects `ChatSessionLifecycle` and passes the resulting key
to a server-side room Actor.

```csharp
var session = await gameServer.StartSessionAsync<ChatSessionLifecycle>(
    playerName, call.ConnectionId);
```

Later requests can read `call.CurrentSession`. Check for a missing session
before performing work that requires login. The handshake by itself
authenticates no player. See [Hotfix service binding](hotfix/service-binding.md).

### Choose an Operation

| Operation on [`ILakonaGameServer`](../src/Lakona.Game.Server/ILakonaGameServer.cs) | When to use it |
| --- | --- |
| `StartSessionAsync<TLifecycle>(ownerKey, connectionId)` | Create and bind a session with a specific lifecycle handler. |
| `StartSessionAsync<TLifecycle>(ownerKey)` | Create an unbound session and choose its handler now. |
| `StartSessionAsync(ownerKey, connectionId)` or `StartSessionAsync(ownerKey)` | Use either creation path without a business lifecycle handler. Framework cleanup, tickets, recovery, and delivery still apply. |
| `BindSessionAsync(session, connectionId)` | Complete a deferred first binding or replace an established binding. |
| `MarkSessionDisconnectedAsync(session, connectionId)` | Mark the matching binding disconnected. Omitting the connection ID marks the session regardless of the last connection. |
| `GetSessionItemAsync`, `GetSessionItemsAsync`, `SetSessionItemAsync`, `RemoveSessionItemAsync` | Access [session metadata](#session-items). |
| `TerminateSessionAsync(session, reason, ...)` | End that exact session, for example to enforce single login. |

The generic overloads require a class implementing `IGameSessionLifecycle`.
Every operation is part of the required server interface. Production
implementations must supply the full contract. Focused test fakes must
declare any unsupported operations explicitly. Generated proxies and
application code need no endpoint name.

### Session Directory

The registry indexes sessions by `GameSessionKey` and maintains a reverse
connection index for disconnect handling. The current connection ID
identifies the binding. The directory holds no callback objects or
callback types. When sending, Lakona asks the current connection's
generated endpoint binders for the requested callback proxy. One session
can therefore use every callback contract exposed by its current connection.

Binding a different active session to an occupied connection is invalid.
The old binding must end first. Termination closes its connection, so a
new login may require a new connection.

## Handshake Gate

An RPC connection first exchanges `ClientHello` and `ServerHello`.
Before completion, business RPCs fail with `HandshakeRequired` and no
user Hotfix service runs. The handshake negotiates the protocol and the
server's heartbeat, resume, and reliable delivery policies. An initial
handshake has no ticket. A recovery handshake presents an opaque ticket
to the [same endpoint](#recovery-ticket-and-gateway-affinity).

### Admission and Deadlines

The RPC host reserves an active-connection slot atomically before creating
an RPC Session. Game hosting then reserves a pending-handshake slot and
starts the endpoint's handshake deadline. The pending limit cannot exceed
the active limit. Either budget can reject a new connection immediately,
without an unbounded wait queue.

```mermaid
flowchart TD
    T["Transport accepted"] --> A{"Active-connection<br/>capacity available?"}
    A -- "No" --> RX["Reject transport"]
    A -- "Yes" --> R["Reserve active slot<br/>create RPC Session"]
    R --> P{"Pending-handshake<br/>capacity available?"}
    P -- "No" --> C["Cancel RPC Session<br/>cleanup releases active slot"]
    P -- "Yes" --> L["Acquire pending lease<br/>start exact deadline"]
    L --> H{"Valid ClientHello<br/>before deadline?"}
    H -- "No" --> TO["TimedOut or rejected<br/>cancel RPC Session"]
    TO --> C
    H -- "Yes" --> SH["Send ServerHello"]
    SH --> E["Established<br/>release pending slot"]
    E --> B["Business RPC enabled"]
    B --> X["Connection closes"]
    X --> C

    Q["Disconnect, timeout, and completion<br/>may race"] -.->|"each lease releases exactly once"| L
```

A successful handshake moves the lease to `Established`, cancels the
deadline, and releases the pending slot. A timeout cancels pending work
and the RPC Session. It cannot publish a successful `ServerHello`. Exactly
one transition releases each lease when timeout, completion, and disconnect
race. The active slot stays reserved through RPC Session cleanup.

The handshake deadline limits establishment only. It sets neither a
maximum connection lifetime nor the retention period of a Game Session.
See [endpoint configuration](configuration.md#endpoints).

### Protocol Versions

| Layer | Contract |
| --- | --- |
| RPC envelope | [Wire protocol v1](rpc/wire-protocol-v1.md) carries framework and business calls. |
| Game handshake | v2 reports whether Reliable Push is enabled. A ticketed hello appends the nonnegative 64-bit `LastReceivedSequence`. An initial hello omits it. The reply omits the legacy push ACK flag. |
| v1 compatibility | Reliable endpoints reject v1. Best-effort endpoints can accept it and reply in the original format. |
| Control messages | `LakonaInternalCodec` v1 encodes framework payloads independently of business serialization. |

The default handshake carries no application metadata about endpoint
transport, serializer, server identity, wall clock, runtime, platform,
game version, build, or capabilities. Keep such metadata in application
contracts unless a framework operation needs it.

### Control Message Encoding

Service ID `0` is reserved for Game control calls and notifications.
Generated business contracts use positive IDs. The selected endpoint
serializer starts with business payloads after the handshake. Node-to-node
cluster traffic, notification relay envelopes, and remote Actor payloads
use the [cluster codec](cluster.md#cluster-rpc-composition).

`LakonaInternalCodec` is the framework-owned v1 payload codec for
Lakona.Game control messages. It covers `GameClientHello`, `GameServerHello`,
`GameHeartbeatRequest`, `GameHeartbeatReply`, `GameSessionEstablished`,
`ReliablePushMetadata` and `SessionTerminationNotice`. New Lakona.Game
framework-internal payloads must add an explicit codec kind and layout instead
of routing DTOs through endpoint `IRpcSerializer`.

Control message layouts are a package-set contract. Upgrade the generated
client, client runtime, abstractions, and server runtime together. The
v1 handshake exception above does not make mixed package sets supported.

`Lakona.Game.Abstractions` must remain free of concrete serializer package
dependencies such as `Lakona.Rpc.Serializer.Json`,
`Lakona.Rpc.Serializer.MemoryPack`, `MemoryPack`, or
`MemoryPack.Generator`. Framework-control DTOs must not require user projects
to add JSON converters or MemoryPack attributes. Malformed framework-internal
request payloads are protocol-level bad requests (`RpcStatus.BadRequest`), not
business failures.

## Connection Binding

### First Binding

Creating a bound session and binding a previously unbound session use the
same exchange. An unbound session has no endpoint policy until this step.

1. Reserve the connection. Keep the candidate hidden from session lookups.
2. Send a reserved `GameSessionEstablished` notification with the session
   ID and opaque ticket. Wait for the client to apply them and acknowledge
   establishment. This acknowledgement is independent of push sequencing.
3. Commit the binding, delivery policy, and serializer profile together.

A candidate disconnect invalidates the attempt. Rollback revokes the
provisional ticket and releases the reservation. If the ticket may have
reached the client, the server closes that connection to prevent a late
acknowledgement from confirming another attempt.

If this call created the session, failure removes it. If the session was
created earlier, it keeps its key, items, and lifecycle selection and can
retry on another endpoint. A custom registry needs
`IGameSessionEndpointBindingRegistry` for deferred first binding. The base
registry contract covers combined create-and-bind and established rebinds.

### Replacement and Rollback

A recovery handshake rechecks the original ticket under the binding
reservation. It keeps that ticket and skips first-binding notification.
The old connection remains reserved during preparation, so its disconnect
is still observed and no other session can take it. Outbound delivery can
use it only while it remains connected. The candidate stays hidden until
commit.

| Event during preparation | Completion | Result |
| --- | --- | --- |
| Old connection stays connected | Rollback | Restore the old binding. |
| Old connection disconnects | Rollback | Remain disconnected with the original disconnect deadline. |
| Old connection disconnects, replacement stays connected | Commit | Use the replacement. Late old disconnects do not affect it. |
| Replacement disconnects | Commit | Reject commit. Rollback can still restore a connected old binding. |
| Session terminates or is removed | Rollback | No effect. Terminal or removed state wins. |

Commit, removal, termination, and expiration release the old reservation.
A repeated disconnect has no effect. If both bindings name the same
connection, its disconnect invalidates the candidate and rollback target.

### Deadline at Reservation

Every binding entry point, including `BindSessionAsync`, must check the
disconnect deadline under the same lock that reserves the binding.
At or after expiry reject before changing any mapping or clearing the
deadline. Custom registries must check at reservation time even after a
successful resume lookup.

A reservation made before expiry can commit later. A failed or canceled
attempt restores the original deadline, even if it has passed. Rollback
never restarts the window. An unbound session has no disconnect deadline,
so delayed first binding remains possible.

Connection replacement is ordered within a session. Starting with Game.Server
0.61, the built-in registry assigns `BindingVersion` 1 on the first committed
binding and advances it on each committed replacement, including reconnection
after disconnect. Repeating an active binding and rolling back a reservation
leave the version unchanged. The resumed and disconnected lifecycle requests
carry this version. A value of zero means no committed order is available,
including provisional snapshots and older registry implementations.

Callbacks for consecutive bindings can finish out of order. Compare the owner,
session and version inside the business mutation. Apply a resume only for a
strictly newer version of that session. Retain the highest observed version on
disconnect, even if its resume has not arrived. Clear only the matching current
connection. Expiration still targets the exact session. Reset the comparison
when installing a new session. A custom registry must supply ordered versions
or provide an equivalent authoritative check before replacing a connection.

The properties are additive and do not change the client wire protocol.
Older handlers can ignore them but cannot enforce this ordering. Deploy the
framework before handlers that read them. When forwarding events between
nodes, update both ends before relying on ordered delivery to business state.

## Hotfix Lifecycle Contract

### Select a Handler

Implement `IGameSessionLifecycle` on a `[HotfixLifecycle]` class in
`Server.Hotfix`. The following methods show the three required signatures.
Replace the empty implementations with the game's presence and cleanup
policy.

```csharp
[HotfixLifecycle]
public sealed class GameSessionLifecycle : IGameSessionLifecycle
{
    public ValueTask SessionDisconnectedAsync(HotfixLifecycleCall<GameSessionDisconnectedRequest> call) => default;

    public ValueTask SessionResumedAsync(HotfixLifecycleCall<GameSessionResumedRequest> call) => default;

    public ValueTask SessionExpiredAsync(HotfixLifecycleCall<GameSessionExpiredRequest> call) => default;
}
```

Choose a handler per session. A game with two connections can use
different handlers, both marked `[HotfixLifecycle]`.

```csharp
var control = await gameServer.StartSessionAsync<ControlSessionLifecycle>(ownerKey, connectionId);
var realtime = await gameServer.StartSessionAsync<RealtimeSessionLifecycle>(ownerKey, realtimeConnectionId);
```

There is no global default handler. A resumed session keeps its original
selection. Several sessions may share the same generation-owned handler
instance, so store per-session data in stable metadata or game Actors.

### Callback Timing

| Callback | When the selected handler runs |
| --- | --- |
| `SessionDisconnectedAsync` | The binding has been marked disconnected. The session may still recover. |
| `SessionResumedAsync` | Once per committed replacement, after a matching heartbeat completes replay and before the heartbeat returns. |
| `SessionExpiredAsync` | Cleanup has removed the disconnected session. Explicit termination never generates this callback. |

A replacement can precede detection of the old disconnect. Check the
exact session and connection before changing player state. An earlier
session's cleanup could otherwise remove a player who already logged in
again.

Initial login, a failed binding, a mismatched heartbeat, a replay gap,
and a replacement lost before its confirming heartbeat produce no resume
callback. Later periodic heartbeats cannot repeat it. Resume callbacks
also run when Reliable Push is disabled. With replay enabled, the gateway
has sent the missing suffix before the handler can publish new work.
Failures are logged and contained. These in-process callbacks have no
durable retry or power to roll back recovery.

`HotfixLifecycleCall<TRequest>` contains only `Request` and marks lifecycle
contract signatures. It has no services, actors, game server, connection or
current-session properties and does not implement `IHotfixCallContext`. Inject
`ActorAccess`, `ILakonaGameServer` and business services through the constructor.
The framework keeps the implementation's generation alive until the call ends.

The three requests carry `OwnerKey`, `SessionId`, and `ConnectionId`.
The connection is the disconnected or expired one for cleanup and the
replacement for recovery.

### Handler Identity Across Reloads

The framework stores only a stable identity derived from the implementation's
assembly simple name and full type name. It does not retain Hotfix Types,
instances, delegates or closures in session bindings. Callbacks resolve that
identity in the active execution generation under a lease. Creation rejects a
handler absent from the published generation. Publication atomically rechecks
all live selections and pending expiration callbacks against the candidate.
Removing or renaming a referenced handler rejects the update. End the affected
sessions and drain callbacks before removing it. Changing the implementation
without renaming it updates existing sessions at their next callback.

Expiration keeps the binding until callback processing finishes, even though the
session record was already removed. Termination, creation rollback and session
removal release bindings. A failed termination of an already expired session
must preserve the binding until its pending expiration callback finishes.

The expiration scan accepts cancellation until the registry hands off a batch.
After handoff the cleaner finishes every ticket revocation and releases lifecycle
bindings even during shutdown. Custom ticket stores must bound their own work.
A failed revocation suppresses that session's callback and is reported after
the remaining entries have been processed. Expiration callbacks are cancellable.
Shutdown can skip pending callbacks, and later scans do not replay them.
These process-local bindings share the session owner's
lifetime and do not imply recovery across owner process restarts.

### Interface Discovery

The attribute takes no contract argument. The framework infers lifecycle
contracts from implemented interfaces with `HotfixLifecycleCall<TRequest>`
parameters. Every method takes one such argument by value and returns
`ValueTask` or `ValueTask<TResult>`. `LAKONA20059` rejects missing or
malformed contracts. Ordinary C# interface implementation gives compiler
checks, rename support, and IDE navigation.

Each lifecycle interface binds independently. Inherited methods and
explicit implementations are supported. Duplicate implementations of a
general lifecycle contract prevent publication. The per-session selection
of `IGameSessionLifecycle` deliberately allows several classes. These
local interface calls need no method attributes or numeric IDs. Unrelated
interfaces such as `IDisposable` remain outside discovery.

### RPC Lifecycle Bridge

`Lakona.Rpc.Server` exposes neutral connection events without depending on
the game framework. `Lakona.Game.Server` registers the observer, validates
required contracts, and translates connection loss into the disconnect
transition above. Server.App composes transports and serializers. Keep
presence, matchmaking, and room-leave decisions in Hotfix handlers.
Avoid putting this policy in App runtime contracts or App
`*LifecycleService` implementations.

## Framework Heartbeat

After the handshake the generated `LakonaGameClient` starts one framework
heartbeat loop. A heartbeat carries the client's `SessionId` once the
client has a session. It never exposes the full `GameSessionKey`. A
heartbeat without a session ID can check the connection but cannot trigger
replay. A matching session ID and a pending replay hold are both required.

### Timing and Scheduling

The default heartbeat policy uses a 15 second interval and 45 second timeout
unless the resolved server policy says otherwise.

`Lakona:Heartbeat:Interval` and `Lakona:Heartbeat:Timeout` are the only client
heartbeat policy for Game connections. Every connection, including recovery,
uses the policy returned by its server handshake. `LakonaGameClientOptions`
does not inherit `RpcClientOptions` or expose `KeepAlive`. Its internal RPC
client leaves active KeepAlive probing disabled. Standalone RPC clients retain
their independent KeepAlive configuration. Passive Ping/Pong handling remains
available on Game connections.

The Game interval is the delay before the next heartbeat request. The timeout
bounds that request, including local response dispatch. Pausing an engine's
dispatch context can therefore consume the timeout even after a response has
arrived. Development environments can increase the server heartbeat timeout
to tolerate bounded pauses. Increasing it also delays detection of a silent
peer. Heartbeat failure still triggers automatic recovery. The session resume
window separately limits recovery after disconnection.

The request and reply use `LakonaInternalCodec` and need no business DTO
formatters. For single-threaded dispatch and deadlines, see
[Connection Attempts](#connection-attempts).

A claimed heartbeat confirms the session **on this connection**. During a
binding change, matching claims on either connection wait for the decision
and recheck the registry. Commit confirms the new connection, rollback keeps
the previous one if still connected. Cancellation abandons only that caller's
wait. Anonymous keepalives do not wait. A retained termination still reports
its reason. Replay and resumed handlers can overlap a later replacement, so
the server rechecks the binding before acknowledging their completion.

Custom registries with provisional bindings return
`GameSessionHeartbeatResult.BindingPending(session, bindingChanged)` on both
connections. Complete the signal on commit, rollback, disconnection, removal
or termination, independently of any individual heartbeat. The signal asks
the server to read again. It does not acknowledge a binding or add a wire
status. Return `ConnectionOnly` only when no binding is awaiting a decision.

### Heartbeat Results

| `GameHeartbeatStatus` | Meaning |
| --- | --- |
| `Ok` | An anonymous keepalive or a matching committed binding was confirmed. |
| `StateLost` | The binding is missing or mismatched, or the protocol is unsupported. The session may still be active on a replacement connection. |
| `StateRefreshRequired` | The replay history no longer covers the receive cursor. |
| `Terminated` | The server has ended the session. |

Transport failure or a timeout can start recovery. An explicit loss,
refresh, or termination reply instead tells the client why it cannot
continue this session. See [Recovery Outcomes](#recovery-outcomes).

## Game Client Lifecycle

### Connection Attempts

For a recovery-capable client, pass a factory that creates a fresh configured
transport for each connection generation.

```csharp
Func<ITransport> createTransport = CreateConfiguredTransport;
var options = new LakonaGameClientOptions(createTransport, serializer);
var gameClient = new LakonaGameClient(options, callbackReceiver);
await gameClient.ConnectAsync(cancellationToken);
// Invoke the project's business login through gameClient.Api.
// Keep gameClient alive until logout/shutdown, then await DisposeAsync().
```

Use `Lakona.Rpc.Core`, `Lakona.Game.Client`, and the project's generated client
namespace. `CreateConfiguredTransport` is an application method. Subscribe to
`ConnectionStateChanged` before connecting and queue UI work for the main thread.
An existing presenter may also query `ConnectionState`. Keep resumable game state while
`Reconnecting`, and offer a fresh connection/login path after terminal recovery
failure. The bundled [Game Client Integration Skill](../skills/lakona-integrate-game-client/SKILL.md)
provides the implementation workflow and a Unity presentation example.

The transport selects the [RPC scheduling policy](rpc/architecture.md#single-threaded-client-scheduling).
On a single-threaded player the default recovery scheduler measures elapsed
time using the same monotonic clock as the heartbeat, cursor save retries
and connection deadlines. Custom recovery schedulers, loggers, and cursor
stores must work on that host without background threads.

`LakonaGameClientOptions.ConnectTimeout` covers transport startup and Game
hello together on each attempt. The default is eight seconds for a transport
bound to the player loop and infinite for ordinary transports. The session
resume window still bounds the entire recovery, including backoff, attempts
and the recovery heartbeat. Pass a factory creating a new transport on the
same host loop for each attempt. The framework cannot drive timers created
by application code with `CancellationTokenSource.CancelAfter`.

The C# generated client normally learns its session from the server's
establishment notification. For a manually managed login, call
`StartSessionAsync` only on a live, ready connection without a session. This
creates a local binding without a resume ticket. Repeating the active ID does
nothing and keeps the current cursor. A different ID, a pending establishment,
a terminal session or a reconnecting connection rejects manual initialization
with `InvalidOperationException`. Disposal rejects it with
`ObjectDisposedException`. Existing wrappers that manually switched IDs must
wait for the new server establishment or use a separate client.

Custom wrappers using `LakonaGameClientCore` directly can still start a new
identity. A change of identity clears the old ticket. A manual start for the
same ticketed ID preserves the existing binding. A later start, end, terminal
outcome or disposal invalidates a pending cursor load. The direct Core ignores
a superseded result. The generated client reports a failed manual start.
Each snapshot reads the session identity and its current receipt cursor
together, including receipts processed since the session started.

The first failure is visible before candidate cleanup finishes. Starting the
transport reports `ConnectFailed`. After transport startup, a failed Game hello
(including protocol validation) reports `HandshakeFailed` instead of the earlier
`ConnectFailed`. Cleanup errors are logged separately. A recovery rejection
committed before the deadline remains final even if disposal outlasts the window.
A rejection arriving at or beyond the deadline cannot replace expiration.

### Connection State and Session Phase

`ConnectionState` tracks the connection. `Snapshot.Phase` tracks the
session. A newly connected client may be ready to log in without an
active Game Session. Even an `Active` session does not establish that
the game has synchronized a player's inventory or room.

| State | Meaning |
| --- | --- |
| `Created` | Initial connection has not started. |
| `Connecting` | Initial transport connection and Game handshake are in progress. |
| `Connected` | The current connection completed Game initialization or recovery confirmation. |
| `Reconnecting` | Recovery is pending or in progress, including waiting for the stopped generation to drain, backoff, handshake, and recovery confirmation. |
| `Disconnected` | Recovery was unavailable, rejected or expired, or reliable-push cursor storage failed. |
| `Disposed` | Disposal has started. The client cannot be used again. Await `DisposeAsync` for cleanup completion. |

`IsConnected` means exactly
`ConnectionState == LakonaGameConnectionState.Connected`. The state and
session phase are separate reads. Neither a state read nor possession of
an `Api` proxy guarantees that the next RPC will succeed. Query the
generated client. `options.Transport` may refer to a previous connection.

### State Notifications

`ConnectionStateChanged` reports transitions using `LakonaGameConnectionStateChange`
with `PreviousState` and `CurrentState`. Subscribe before `ConnectAsync` and read
`ConnectionState` to render the initial state. Subscribing does not replay state,
and setting the same state does not produce another notification. Each transition
captures its subscribers. Removing a handler prevents future transitions from
capturing it, but already queued notifications can still call it.

Notifications are serialized in transition order outside lifecycle locks.
The default scheduler uses the thread pool independently of RPC message
dispatch. Single-threaded clients post to their host loop. Marshal UI
work to the engine's main thread and ignore notifications from a replaced client
owner. The payload describes a past transition. The property may already report
a newer state. Subscriber exceptions are isolated and logged under
`Lakona.Game.Client.Connection`. Subscribers must not block or use `async void`.
Connection, recovery, and disposal do not await state subscribers. `Disposed`
can be notified before cleanup completes. Await `DisposeAsync` for completion.
The existing `Disconnected` event continues to report terminal recovery failure,
with no ordering guarantee relative to asynchronous state notification delivery.
It invokes subscribers in registration order. An exception from a subscriber
or its logger cannot suppress the remaining subscribers or change disposal.

### Recovery Ownership and Disposal

`LakonaGameClientLifecycle` coordinates connection, recovery, and disposal.
`LakonaGameClientCore` owns session, heartbeat, and Reliable Push state.
The initial `ConnectAsync` synchronization context, the client, its `Api`,
service proxies, and callback receivers survive a transport replacement.
**Calls assigned to the failed connection fail and are never replayed.**

Automatic recovery requires a live Game Session, its resume ticket and a
transport factory. A stopped RPC runtime can appear as `Reconnecting` while
the ordered dispatch queue drains. The client decides whether to retry after
that queue has delivered pending session notices. A `Terminated` or
`StateLost` session keeps its outcome and discards the ticket. A new login on
a still-live connection can establish a new session and ticket.

A disconnect before login, a local session without a ticket, or a client
built with a single transport ends in `ConnectionFailed` with the missing
prerequisite in `Snapshot.Failure`. The client reports `Disconnected` without
a new handshake, retry delay or recovery deadline. Pass a transport factory
to enable recovery. Disposal still waits for the failed connection to stop.

The C# factory overload creates its first transport immediately for scheduling.
Each lifecycle reserves one factory transport at construction and disposes it
even if connection never starts. Reusing factory options requires a fresh
transport per invocation. If no lifecycle or generation ever claims the first
transport, the creator of the options owns it. A directly supplied transport
also stays with its caller until a connection attempt claims it. Once claimed,
the client disposes the transport even if connection or setup fails.

Connection state is queried on the current RPC generation, so a locally stopped
runtime is visible as `Reconnecting` even while its terminal event is waiting for
queued work to drain. Transport-driven recovery starts through that existing
event. A heartbeat failure can independently request recovery and stop the old
runtime. State queries do not initiate recovery or change event timing. Previous-generation
cleanup cannot change the replacement's state. Initial connection failure or
cancellation follows the existing automatic disposal path to `Disposed`, with
the exception and `Snapshot.Failure` carrying the failure information.

The C# lifecycle dispatcher binds registered notifications before starting each
replacement connection. A handler added during recovery is eligible for future
dispatches on the candidate. It cannot replay frames already dispatched.
Duplicate registrations fail without changing the next generation. Register
before connecting to cover the full replay window. Business calls through
the dispatcher remain unavailable until the replacement passes confirmation.

An eligible heartbeat timeout or RPC failure marks the connection as
`Reconnecting` and stops new business calls from using it. The recovery owner
stops that connection, fails its pending calls, and starts the same recovery
flow used for a transport disconnect. A heartbeat failure and the following
disconnect notification count as one failure. If the replacement fails while
the previous recovery is finishing cleanup, its recovery waits for that cleanup
and then runs. The new failure is not discarded. Results from a retired heartbeat
cannot change the replacement connection's state, and cancellation during
shutdown does not start recovery.

Explicit `StateLost`, `Terminated` and `StateRefreshRequired` decisions end the
current recovery attempt at either the handshake or the immediate heartbeat.
The client preserves the server's reason, reports one disconnection, and
never publishes or retries the rejected connection. A delayed or failed
candidate cleanup cannot replace that outcome. A transport failure while
waiting for the heartbeat remains retryable within the recovery window.
On an already published connection, a periodic `StateLost` or `Terminated`
reply ends the session and leaves the connection available for a new login.

For a rolling upgrade deploy Game.Client 0.7.3 or later before Game.Server
0.61.1. Older clients can retry explicit confirmation rejections. Older
servers can accept a stale session claim as an anonymous keepalive. Both
updates use the existing heartbeat payload and status codes.

Disposal cancels and joins initial connection work as well as recovery before
releasing shared state. Concurrent disposal callers await the same cleanup.
For generated facade and callback wiring, see
[RPC Source Generation](rpc/source-generation.md#project-configuration).

## Session Recovery

### Recovery Ticket and Gateway Affinity

The generated Game handshake is the only client-facing recovery entry
point. The ticket is opaque, reveals no `GameSessionKey`, and must stay
out of business requests. Do not add a parallel resume service. Games
can recheck authentication and player state after recovery and terminate
or replace a session through `ILakonaGameServer`.

The ticket is scoped to the original transport, serializer, listener
address and path, delivery policy, and exposed RPC service set. Recovery
requires that endpoint on the original gateway incarnation. The built-in
registry, tickets, and replay history live in process memory. Another
gateway cannot reconstruct them from the player ID or redirect the
client. See [Gateway Ownership](cluster.md#gateway-ownership).

### Confirming a Replacement

Once a Game Session exists, transport loss, a heartbeat RPC failure, or
a heartbeat timeout starts recovery. The client uses a fresh transport
for each attempt. An accepted recovery handshake establishes the binding.
The immediate heartbeat confirms the session and completes any required
replay before the client publishes the connection as recovered. Periodic
heartbeats then resume. The following example uses a reliable endpoint.

```mermaid
sequenceDiagram
    participant C as generated client
    participant E as same configured endpoint
    participant S as session registry
    participant O as gateway replay buffer

    C-xE: Heartbeat or connection fails
    Note over C: Calls assigned to the failed generation fail
    C->>E: Send ticket and receive cursor on a fresh connection
    E->>S: Validate endpoint identity, ticket and deadline
    E->>O: Check cursor coverage on reliable endpoints
    alt Continuity is valid
        E->>S: Commit replacement binding with replay hold if reliable
        E-->>C: Recovery handshake accepted
        C->>E: Immediate heartbeat confirms the session
        alt Binding lost or session terminated
            E-->>C: StateLost or Terminated
        else Complete suffix available
            E->>O: Recheck coverage under the delivery lock
            O-->>C: Send missing notifications in order
            O->>S: Open live delivery for this binding
            E-->>C: Heartbeat OK
        else History moved past cursor
            E-->>C: StateRefreshRequired
        end
    else Attempt is retryable before deadline
        E-->>C: Retryable transport or handshake failure
        Note over C,E: Retry with bounded backoff and a fresh transport
    else Continuity is lost
        E-->>C: StateLost, StateRefreshRequired, or Terminated
    end
```

### Recovery Deadline

The client fixes one deadline when it accepts a connection failure. Waiting for
an earlier recovery or connection cleanup, retry delays, connection setup,
handshake, and the recovery heartbeat all consume that same window. A new
attempt does not reset it. At expiry the client reports `StateLost` and
`Disconnected` once, with a `TimeoutException`, and cancels outstanding recovery
I/O. It reports this result without waiting for transport cleanup to finish.
Cleanup remains owned by the client and `DisposeAsync` joins it. Custom
transports must honor the cancellation and cleanup contract.

A throwing cancellation callback cannot skip the remaining cleanup or suppress
the terminal recovery event. All callers of `DisposeAsync` observe the same
result after cleanup, including cancellation errors and any later disposal
failure. Explicit disposal alone never publishes a recovery failure.

Publishing the recovered connection ends the deadline even while the old
one is being cleaned up. A late reply or session notice cannot publish an
expired candidate or revive its session. Disposal cancels recovery without
reporting a timeout.

The C# generated client's
`SessionResumeWindow` stays at the last published value while a replacement
is pending. The replacement uses its own heartbeat timeout for confirmation.
Rejection or expiration leaves the previous window intact. Only publication
selects the new window for the next disconnect.

An injectable scheduler controls deadline waits and bounded exponential
backoff with jitter. The default scheduler uses UTC on ordinary transports
and derives time from monotonic elapsed time on a single-threaded player.
The built-in scheduler implements `IGameSessionDeadlineScheduler`. Its
`DelayUntilAsync` accepts an instant on the same timeline as `GetUtcNow()`
and a `GameSessionRecoveryWaitKind` identifying a retry or the independent
deadline. A retry may have exactly the same due time as the deadline.
Scheduling either wait late must not start a fresh interval. The player
loop uses its original clock origin and processes due work on a tick.
The runtime rechecks eligibility before publishing a replacement even
when a timer notification runs late.

Existing `IGameSessionRecoveryScheduler` implementations continue to receive
relative waits, including zero-duration retries. They cannot account for a
pause before a duration is registered. Implement the optional interface for
custom clocks that can advance concurrently. Compare the instant with the
current time and register the wait atomically, complete already-due waits
immediately, and honor cancellation. The clock only wakes the client.
The client decides whether recovery, timeout or disposal won.

### Recovery Outcomes

| Observation | Client phase | Application action |
| --- | --- | --- |
| Replacement confirmed | `Active` | Continue with the same session. Reconcile any requests whose result is unknown. |
| `StateRefreshRequired` | `RefreshRequired` | Stop applying incremental updates. Establish a fresh session and reload authoritative state. |
| `StateLost` or expired recovery deadline | `StateLost` | Authenticate again and create a session. The old push sequence cannot continue. |
| `Terminated` | `Terminated` | Honor the terminal decision even if no notice arrived. |
| Persistent cursor storage failure | `ConnectionFailed` | Inspect `Snapshot.Failure` and restore storage before starting a fresh client. |

A retryable transport failure consumes the same recovery window. A loss of
continuity cannot be turned into a successful resume by retrying the old
ticket. A new login cannot retrieve a lost process's pending notifications.

## Publishing Notifications

### Target a Session

Select an exact session and callback contract. For example, a matchmaking
service with an injected `IClientNotifications` can queue an update.

```csharp
var status = clientNotifications
    .ForSession<IPlayerCallback>(sessionKey)
    .OnMatchmakingStatus(update);
```

The same API applies to Hotfix RPC handlers, Actors, timers, and components.
A Hotfix call has no connection-level callback proxy. Before a session
exists, return data in the business RPC reply. A game that targets a
player chooses that player's sessions itself. The endpoint decides
whether delivery uses Reliable Push for all of its notifications.

### Synchronous Notification Admission Is Intentional

**`Accepted` means the producer has queued the notification locally.**
It does not confirm routing, delivery, client receipt, or completion of a
game action. A room can enqueue updates to many players without waiting
for one network round trip per recipient.

| Admission result | Meaning |
| --- | --- |
| `Accepted` | The bounded queue owns the work and has reserved the applicable command slots. |
| `Backpressure` | A local limit prevented admission. Check every call and decide whether to pace, combine, or persist updates. |
| `Failed` | Admission failed, for example during shutdown. |

After admission, routing or delivery can still fail. A malformed or
foreign locator yields `RouteNotFound`. A valid locator for an exact
gateway incarnation that has left the cluster yields `StateLost`.
`CallbackUnavailable` identifies a missing binding. Authorities and
transports can fail, and later byte or queue reservations can encounter
backpressure. Detached work reports later failures through diagnostics.
Request-associated publication also participates in the response barrier.

Do not change the default generated notification methods to return
`ValueTask<ClientNotificationStatus>` merely to strengthen the meaning of
`Accepted`. Such a change requires a separate measured decision covering Room
throughput, suspended work, queue growth, tail latency, and failure behavior.
An owner-confirmed admission mode must be a clearly named opt-in interface or
delivery class and must not silently change the synchronous contract.

Keep accepted payloads read-only. Admission may retain the original object,
including arrays, nested collections and pooled memory. The generated call
does not promise a snapshot at admission. The encoder reads the payload later
and replay uses the resulting bytes. There is no general signal that a caller
can now reuse borrowed storage. For example, copy a pooled segment with
`payload = buffer.AsSpan(0, length).ToArray()` before enqueueing it. Copy nested
mutable data too. A single immutable snapshot can be shared across recipients.
On rejected admission the producer retains ownership.

### Notification and Response Publication Order

Before returning a service response, the runtime waits for notifications
registered in that request's publication scope to finish target delivery.
The Game endpoint captures the requesting Game Session at admission. Only
notifications to that session participate, even during a pending replacement,
rollback, takeover or disconnect. Identity includes the session ID. Two
sessions for the same player are distinct recipients.

For an initially unbound client, a successful binding on the request's own
connection sets the origin once. This also filters notifications queued
earlier in the same login. A prepared binding, a login on another connection
or a binding committed after the handler closes cannot change the selection.
An unbound request that never establishes a session and an internal RPC both
wait for all their own publications. Actor work items propagate the scope
explicitly. Detached work after scope closure is outside this guarantee.

Each notification queue work item reports delivery completion, including remote
owner replies, failure, and shutdown. The response barrier waits these captured
items, not for the entire session queue to become idle, and never waits for client
business processing. A publication failure after the handler returns has its
own log entry and sanitized `InternalError` message. The operation may already
have completed. The framework never automatically retries the RPC.

The queue owns an in-flight command until its write finishes. A response
wait retains the target and completion result independently of the payload.
Reliable replay history has its own retention budget. Completed callbacks
are released as the response wait advances, including on failure and cancellation.

A publication admitted ahead of replay while the hold is active returns
`Retained`. The rolling history holds the record for replay. This result also crosses the
remote batch protocol and cannot satisfy the response barrier. Business request
admission rejects `ReliableReplayPending` while framework recovery traffic remains enabled.

A publication barrier covers only the work captured for this response.
Replaying notifications cannot replay the RPC that produced them.

## Reliable Push and Resume

An endpoint explicitly enables Reliable Push. The owning gateway assigns
each notification a session sequence and retains a bounded history.
Best-effort endpoints send callbacks without replay. Both support
[session recovery](#session-recovery).

```mermaid
flowchart LR
    B["Business notification call"] --> Q{"Bounded local admission<br/>has capacity?"}
    Q -- "No" --> BP["Backpressure"]
    Q -- "Yes" --> A["Accepted<br/>framework owns queued intent"]
    A --> L["Resolve exact session gateway"]
    L --> G["Gateway encoded by SessionId"]
    G --> R{"Reliable push enabled?"}
    R -- "No" --> P["Best-effort callback send"]
    R -- "Yes" --> O["Assign next session sequence"]
    O --> H["Keep bounded history"]
    O --> P2["Send if live delivery is open"]
    P2 --> C["Client receive queue"]
    C -. "cursor on resume only" .-> H

    F["Remote business node"] -.->|"relays unsequenced intent only"| G
```

Only the gateway encoded in the framework-created `SessionId` assigns
reliable sequences, retains encoded commands and replays them. A remote
producer relays unsequenced intent to that exact gateway. If the locator is
stale or the owner or session is gone, the background attempt fails and the
framework records the failure. The calling node cannot create replay history
for another gateway. Only the original gateway can replay its history.

The public keys and defaults belong to
[Configuration](./configuration.md#session-resume) and
[endpoint configuration](./configuration.md#endpoints).

### Live Delivery and Replay History

The gateway serializes publication, replay and history removal for each Game
Session. After encoding and waiting for earlier deliveries, the gateway
checks the committed serializer profile with the session registry before
allocating a sequence. Custom registries must return the profile only while
the session is live or resumable. This check authorizes the publication.
Termination and expiry reject late writes without advancing the sequence or
evicting another session's records. A disconnect inside the resume window
still allows retention. Removal waits for deliveries that already committed.

Sequences start at 1. The retention limits bound the most recent contiguous
suffix. An old record can leave history without interrupting live sends,
failing the publishing RPC or invalidating the active session. Even a record
too large for history gets a sequence and a live delivery attempt. A failed
live write closes the affected connection so recovery can account for the
missing sequence.

For example, a long RPC publishes 1,800 updates as the producer queue
drains. With room for 256 records and enough bytes, history covers
sequences 1,545 through 1,800.

| Client cursor | Outcome |
| ---: | --- |
| 1,543 | Sequence 1,544 is missing. Require a state refresh. |
| 1,544 | Replay all 256 retained records. |
| 1,800 | Open live delivery after confirming the binding. No records need replay. |

The producer queue has its own limits. A tight loop can still receive
`Backpressure` before sequencing. Check admission on every call. Combine
replaceable state changes into a snapshot or pace bounded batches. Preserve
events that must survive process loss in authoritative storage.

### Recovery Decision

The client supplies its highest contiguous receive cursor with its ticket.
After resolving the ticket, the gateway checks coverage. Given the latest
assigned sequence `last` and a contiguous retained suffix of `count` records,
replay is possible exactly when `last - count <= cursor <= last`. A new
stream accepts only zero. The cursor cannot grant access, remove records
or change another connection's cursor.

The owner checks coverage before rebinding and again under the session
delivery lock on the immediate recovery heartbeat. Publications between
these checks can move the floor. A gap returns `StateRefreshRequired` without
sending a partial suffix. The generated client enters `RefreshRequired`,
reports `Disconnected` and requires a fresh session and authoritative state.

On success the gateway pins and sends every retained sequence above the
cursor in order. It opens live delivery only after all sends succeed and
an atomic check confirms the same connection still owns the binding. An
empty replay uses the same barrier. A canceled or failed replay leaves the
hold in place. Ordinary heartbeats never replay history.

Concurrent confirmations recheck the binding and its replay hold after
entering the session's delivery queue. Once one confirmation succeeds,
later confirmations for that binding skip the old cursor, even if live
messages have advanced the history. A failed attempt leaves the next
confirmation free to retry. A replacement binding must confirm separately.

### Client Receipt and Application State

The client waits for framework session initialization, suppresses duplicates
and admits the exact next sequence. It advances `LastReceivedSequence` only
after queue admission. A gap stops admission and requires a refresh. The
cursor records receipt. Handlers start in frame order and can interleave
after an incomplete await. Handler failure does not rewind the cursor.
Forced shutdown that discards queued notifications also requires a refresh.
The client has no durable payload inbox or exactly-once business guarantee.

The client keeps its in-memory cursor across transport replacements for
the same Game Session. The default cursor store is in memory. A custom store
receives serialized writes, with up to three attempts and a short delay
between attempts. A retry may cover later contiguous admissions. Persistent
failure sets `Snapshot.Failure.Kind` to `ReliablePushCursorSaveFailed`, moves
the session to `ConnectionFailed` and reports the storage error through
`Disconnected`. Generation checks fence late completions from retired
connections. No push acknowledgement RPC is sent.

The C# runtime uses one automatic writer per receipt generation. While
storage is busy, contiguous admissions advance its target without adding
an asynchronous waiter per receipt. Manual calls still await their own
storage result. A failed initial store read ends the binding without an
establishment acknowledgement. The client reports `ReliablePushCursorLoadFailed`
and the original exception through `Disconnected`. The server cancels the
pending acknowledgement on disconnect and rolls back its provisional binding.

The application owns the injected store. C# client and Core disposal cancel
storage work and join outstanding reads and writes before returning. A store
must cooperate with cancellation and must not await disposal of its owning
client from a store callback. Application notification handlers are independent
of this join and may still dispose the client.

### Custom Registries

Changing the public session registry alone cannot persist the internal
ticket store or replay buffer, transfer the gateway incarnation encoded
in the session locator, or provide cross-owner recovery.

A custom `IGameSessionRegistry` that supports reliable recovery must implement
`TryMarkReliableReplayReadyAsync`. It must atomically verify the committed
connection ID and clear the replay hold for that binding. The default
implementation throws `NotSupportedException`. Heartbeats with no recovery
hold do not require this operation. The existing `MarkReliableReplayReadyAsync`
method remains available to its callers.

Business services and `ILakonaGameServer` do not expose replay controls.
The server owns retention limits. The client follows the selected endpoint
policy and recovery outcomes.

## Server-Initiated Termination

Use `TerminateSessionAsync` to end a session. A raw transport close can
leave the session eligible for recovery.

```csharp
await gameServer.TerminateSessionAsync(
    session,
    SessionTerminationReason.ReplacedByNewLogin,
    message: "This account logged in elsewhere.");
```

`SessionTerminationReason` is the only machine-readable reason.
`SessionTerminationNotice.Message` is optional display context and should not
become a second product-specific reason catalog.

The notice is best-effort. Correct clients must still handle the fallback path
where they only observe a disconnect and then receive
`GameSessionRecoveryStatus.Terminated` or another terminal outcome on
recovery. The server maps `SessionResumeStatus.Terminated` to this
handshake result.

### Commit and Notify

```mermaid
sequenceDiagram
    participant P as Agent or server policy
    participant G as ILakonaGameServer
    participant S as session registry
    participant C as client framework handler
    participant R as RPC Session and transport

    P->>G: TerminateSessionAsync
    G->>S: Commit terminal state
    Note over G,S: Caller cancellation no longer owns cleanup after this commit
    G->>R: Attempt best-effort SessionTerminationNotice
    opt Transport delivers the notice
        R-->>C: SessionTerminationNotice
    end
    Note over G,R: Continue after send, failure, or notify timeout
    G->>R: Cancel exact connection-lifetime lease
    R-->>G: Transport closed and active slot released
    alt Terminal retention disabled
        G->>S: Remove session, indexes, and ticket now
    else Terminal retention enabled
        G->>S: Retain outcome only to existing resume deadline
    end
```

Commit terminal state before sending the fixed notice. New business
requests for the session must fail even if the notice never arrives.
The notice uses the framework channel on the captured binding. It needs
neither a business RPC service nor a callback binder. After at most
`SessionTerminationOptions.NotifyTimeout`, Lakona cancels the exact
connection lease. The RPC host disposes the transport and releases its
active slot.

The caller cancellation token applies only before the terminal registry commit.
After that commit, best-effort notification, connection close, and lifecycle
publication run under framework-owned cleanup cancellation so caller
cancellation cannot leave a terminal Session attached to an open connection.
The captured connection is closed before termination lifecycle handlers run.
Replay buffer cleanup waiting for an in-flight send cannot delay the close that unblocks
it. `TerminateSessionAsync` still awaits the handlers and their cleanup before
returning. `NotifyTimeout` bounds the notification attempt, not arbitrary
business lifecycle cleanup.

Connection close is idempotent when termination, disconnect, timeout, and host
shutdown race.

The terminal registry transition atomically captures the active or prepared
connection binding that it invalidates. Notification and connection close use
only that returned binding. If recovery and termination race, either recovery
commits first and its new connection is returned for notification and close, or
termination commits first and the later recovery binding is rejected.

### Retaining a Terminal Decision

With `KeepTerminalStateForResume=false`, remove the session, reverse
mappings, and ticket immediately. Otherwise keep only the terminal
outcome for the Game Session Resume Window. A disconnected session keeps
its earlier deadline if sooner. At the deadline, recovery reports
`StateLost` even before cleanup runs. The mandatory cleanup later removes
the record, terminal connection index, and opaque ticket. Explicit
termination never produces a `SessionExpiredAsync` callback.

## Business Session State

The framework owns connection bindings, tickets, delivery state, and route
indexes. A business Actor owns the relationship between players and their
sessions. For example, Agar's `UserActor` can track a player's control
and realtime sessions, connection generations, match ticket, room, seat,
and presence.

Keep callback proxies, `RpcSession`, transports, endpoint names, and
framework binding containers out of Actors. The lifecycle request gives
Hotfix code enough information to update the affected session. Losing one
session changes no other session unless the game applies that policy.

### Session Items

Session items cache small pieces of server-side metadata. The only
`GameSessionItemValue` types are `string`, `Int64`, and `Boolean`. A
validated `roomId`, `matchId`, session role, associated session ID, or
membership generation can save a lookup. A cached ID may select an Actor
key, but the generated selector still has to resolve current placement.
A node lease or epoch cannot replace that check.

Session items must not store callbacks, transport objects, DI services, actor
instances or references, hotfix-defined class instances, mutable collections,
durable player data, or room membership authority.

Each session item container is created empty with its `GameSessionKey`. Items
are preserved across disconnect and resume for the same Game Session. Items are
cleared or inaccessible after termination, including terminal-state retention,
and removed when a disconnected session expires.

Session item keys are ordinal, case-sensitive, non-empty strings with bounded
length. Missing reads return `null` so latency-sensitive services can treat
absence as stale, unauthenticated, or not-yet-attached state. Setting or
removing an item for a missing or terminated session is a server programming
error.

Session items are never serialized to clients or shared RPC DTOs. They are not
framework uniqueness constraints and must not be emitted as metric tags.

Hotfix calls receive `CurrentSessionItems` as an immutable per-dispatch
snapshot captured before the hotfix method runs. Mutations through
`ILakonaGameServer` do not update that snapshot. Use `GetSessionItemAsync` for
fresh reads later in the same call.

## Gate / Watchdog / Agent

A game can separate connection ownership, admission policy, and player
state using three application roles. These names describe one composition
pattern. Lakona provides no required base classes for them. The two
channels below illustrate independent sessions with application-defined
roles.

```mermaid
flowchart LR
    C["Client"] -->|"example: control traffic<br/>TCP or WebSocket"| G["Gate<br/>connection owner, no business state"]
    G --> W["Watchdog<br/>authenticate and bind"]
    W --> A["Agent<br/>player-facing business state"]

    C -->|"example: realtime traffic<br/>KCP"| R["Room<br/>high-frequency simulation"]

    G -.->|"cluster route"| A
    W -.->|"exits the steady-state call chain"| G
```

| Role | Responsibility | Has business state | Failure impact |
| --- | --- | :---: | --- |
| Gate | Maintain client connections and forward messages. No business logic. | No | Process loss invalidates its Game Sessions. Agent business state may survive. |
| Watchdog | Authenticate, create or bind Agent, then exit the call chain. | Transient | Affects only new or resuming connections. |
| Agent | One-to-one player service. Holds session-facing state. | Yes | Affects only that player. |

The Gate holds session and replay data in memory. The Agent can survive
a Gate restart if it runs elsewhere, but the client must still establish
a new Game Session and refresh player state. The game decides whether to
keep the realtime connection while the control connection recovers.

| Need | Mechanism |
| --- | --- |
| Gate TCP/WebSocket listener | endpoint configuration and RPC server hosting |
| Gate to Agent routing | generated typed Actor routing |
| Watchdog auth and session bind | user auth plus `ILakonaGameServer.StartSessionAsync` |
| Agent per-player state | actor runtime with per-player `ActorId` |
| Reconnect to the owning Gate | endpoint-scoped ticket in the framework handshake |
| Realtime channel | KCP endpoint plus separate `GameSessionKey` |
| Reliable delivery | bounded gateway history and client receive cursor |
| Server-initiated disconnect | `ILakonaGameServer.TerminateSessionAsync` |

## Runtime Internals

### Session Indexes

The in-memory registry publishes a new immutable item snapshot only when an
item changes. Repeated request reads for an unchanged session reuse the same
snapshot and do not copy the item dictionary. Session, connection, callback,
and terminated-connection indexes remain coordinated during bind,
disconnect, termination, resume, and expiration. High-frequency reads and
heartbeats synchronize only the affected session.

### Generated Callback Dispatch

`ForSession<TCallback>` returns a readonly value-type target. Source generation
adds the callback contract's notification methods as synchronous admission
extensions, so normal publication does not allocate a target object or require
`await`, a cancellation token, a capturing lambda, `DispatchProxy`, runtime
method reflection, or argument lists. Local best-effort delivery keeps the
typed payload and does not serialize merely to rediscover the selected method.
Reliable and remote delivery materialize the bounded command payload required
for replay or cluster transport.

### Per-Session Queues and Remote Batches

Publication returns synchronously after admission to a bounded framework queue.
The queue is FIFO per `GameSessionKey`, while different sessions drain
independently so a slow client does not stall unrelated clients. One short-lived
drain owns a session's current burst. The framework does not create one
`Task.Run` per notification. Once admitted, the framework owns route resolution,
reliable sequence assignment, serialization, and the actual callback send.

Clustered delivery bounds total pending commands per process as well as
commands per session. The defaults are 256 commands per session and 65,536
per process. Validate the process limit against measured room fan-out.
Group remote commands by exact gateway incarnation and `GameSessionKey` (both owner key and session id). The producer
waits for each remote reply before taking the next command for the same session.
Even a backlog cannot feed a second command into that batch. The default now
flushes immediately. Set `Lakona:Notifications:BatchWindowMilliseconds` to `10`
to retain the previous delay. A positive window can combine concurrent inputs
for the same key at the dispatcher, at the cost of delaying isolated sends.
Immediate delivery may increase the instantaneous RPC rate. It preserves FIFO,
the per-session reply barrier and the existing wire format.
Local delivery has no remote batch delay.

`MaximumBatchSize` and `MaximumBatchBytes` also flush remote batches early.
A single command above the batch byte threshold is flushed alone, subject to the
final RPC envelope limit. Encoded notifications and remote batches additionally
reserve per-session and process byte budgets until actual delivery completes.
The replay buffer accounts for retained bytes until eviction or removal and
the last active delivery or replay releases the record. See the byte budget defaults
and accounting scope in [Configuration](configuration.md#notifications).

Short-lived drains preserve FIFO per session. Moving to a fixed
session-affine worker pool requires measurements at large session counts.

Each remote batch has one reply barrier, so it contains only one session.
A slow recipient cannot hold another session's batch completion or the RPC
response waiting for that publication. The batch wire format is unchanged.
This isolation trades cross-session RPC coalescing for more independent calls.
Fan-out can therefore use more CPU and allocations even when every recipient
is fast. Existing queue and byte budgets still bound admitted work.

Rejected admission must not retain an empty per-session queue without a drain
responsible for cleanup. Newly created queues rejected by process capacity or
shutdown are retired under their queue lock. Concurrent enqueuers retry through
the queue registry. Existing drains own cleanup of their admitted work. Once
work drains, both capacity and per-session queue entries are released, including
after bursts of rejected notifications to different sessions.

One worker owns a session queue until it retires that queue under the same
lock used for admission. A failed delivery settles that publication and the
worker continues with the next item. A failed worker closes its queue and
fails any pending publications without retrying the in-flight operation.
Both paths return the item and byte reservations. Concurrent shutdown
callers wait for the same cleanup, including when a delivery cancellation
callback fails. Logging and metric failures cannot change admission or
delivery results.

Capacity rejections increment
`lakona.game.notification.backpressure` on the `Lakona.Game.Session` meter.
See [Observability](observability.md#instrumentation-scopes) for reason tags.

Batching changes only transport framing. It never deduplicates, overwrites, or
coalesces an accepted notification. Whether a newer state update supersedes an
older one is business policy and is not inferred from callback or payload type.

### Serializer Profiles

Reliable and remote notifications are encoded once with the target session's
endpoint serializer. A successful binding pins the serializer's normalized
registration name as the session's wire profile. It stays available during
the disconnect retention window. The publisher copies the encoded business
payload into command-owned bytes. The gateway validates the profile before
retaining the command and when delivering it. The generated callback proxy
checks the service and method and forwards those bytes through the RPC channel.
Replay reuses the original payload. The gateway supplies the reliable sequence
and session metadata separately. Local best-effort publication uses typed dispatch
directly on the live endpoint.

On a remote cache miss the publishing node looks up the committed profile on
the exact gateway named by the session locator. A bounded cache keeps successful
lookups for immutable session profiles. Every publishing node must register
the same serializer implementation and wire options for that name, including
application converters or formatters. Use a distinct name when changing wire
semantics. Unknown profiles and mismatches fail delivery. A custom
`IGameSessionRegistry` must support profiled prepare/commit/rollback and
return the committed profile for live and resumable sessions.

## Validation Requirements

Generated bindings, session storage, reliable push, server APIs, and
Hotfix call contexts must stay session-oriented. Tests and source scans
should reject these retired names and direct RPC disconnect subscriptions
in generated projects and framework examples.

```txt
EndpointName
GameEndpointName
SessionEndpointKey
OnEndpointBound
OnEndpointDisconnected
OnEndpointExpired
RpcSession.Disconnected +=
```

Reserve these spellings for negative checks and upgrade explanations.
