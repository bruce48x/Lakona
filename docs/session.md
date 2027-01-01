# Session Lifecycle

Lakona owns one framework game session per accepted game RPC session. It does
not own account, player, character, room, or device aggregation.

This document defines session identity, connection binding, callback resolution, disconnect,
expiration, termination, resume, and the Gate / Watchdog / Agent composition
pattern.

For hotfix-backed service binding, see
[hotfix/service-binding.md](hotfix/service-binding.md).

The framework owns individual game sessions and their connection continuity.
The game owns any relationship between those sessions and product identities.

```mermaid
flowchart LR
    O["Business identity<br/>account, player, character, or device"]

    subgraph Business["Game-owned policy"]
        G["Business session group"]
    end

    subgraph Framework["Lakona-owned session infrastructure"]
        S1["GameSessionKey A"]
        S2["GameSessionKey B"]
        C1["Current RPC connection"]
        C2["Current RPC connection"]
        S1 -->|"zero or one current binding"| C1
        S2 -->|"zero or one current binding"| C2
    end

    O --> G
    G -->|"user-managed relationship"| S1
    G -->|"user-managed relationship"| S2
```

The diagrams establish the lifecycle model. The rules and tables following
them remain the precise contract.

## Reading Map

| Question | Start here |
| --- | --- |
| What exactly is a game session? | [Session Semantics](#session-semantics) |
| When can business RPC begin? | [Handshake Gate](#handshake-gate) |
| What happens after a disconnect? | [Framework Heartbeat](#framework-heartbeat) |
| Which state belongs to Lakona or the game? | [Business Session State](#business-session-state) |
| How does the server end a session? | [Server-Initiated Termination](#server-initiated-termination) |
| How do reliable notifications survive reconnects? | [Reliable Push And Resume](#reliable-push-and-resume) |

## Core Decisions

- A `GameSessionKey` represents exactly one game RPC session.
- One bound RPC connection is associated with at most one active
  `GameSessionKey`.
- Multiple sessions for the same account, player, character, or room are
  user-managed business state.
- `EndpointName` and `GameEndpointName` are not user-facing concepts in
  generated binding, `ILakonaGameServer`, reliable push protocol state, hotfix call
  contexts, or session directory storage.
- `Lakona:Endpoints[]` remains transport listener configuration. It does not
  define framework session sub-identities.
- `GameSessionKey` is server/framework identity. Shared RPC DTOs, generated
  client code, and MemoryPack formatters must not expose, serialize, store, or
  echo it.

## Vocabulary

| Term | Meaning |
| --- | --- |
| RPC connection | One accepted transport connection known to the RPC server. |
| Connection id | Stable framework id for one accepted RPC connection while it exists. |
| Game session | One framework-owned game session identified by `GameSessionKey`. |
| Callback proxy | A transient typed proxy resolved from the session's current RPC connection when sending. |
| Business session group | User-owned grouping such as account, player, character, room member, or device. |
| Transport endpoint | Listener configuration from `Lakona:Endpoints[]`; not part of session identity. |
| Business presence | User-owned online/offline policy derived from session lifecycle hooks. |

One `GameSessionKey` moves through the following framework lifecycle. An RPC
connection may end while the game session remains resumable.

```mermaid
flowchart LR
    N["New session"] -->|"establishment acknowledged"| A["Active"]
    A -->|"connection lost"| D["Disconnected<br/>resume deadline retained"]
    D -->|"valid ticket before deadline<br/>new connection generation"| A
    D -->|"deadline reached"| E["Expired<br/>state removed"]

    A -->|"explicit termination"| T["Terminal"]
    D -->|"explicit termination"| T
    T -->|"retention disabled"| R["Removed"]
    T -->|"existing resume deadline reached"| R

    D -.->|"invalid endpoint, lost owner,<br/>or broken continuity"| F["Recovery reports StateLost,<br/>RefreshRequired, or Terminated"]
```

## Session Semantics

`GameSessionKey` identifies one framework-owned game RPC session. It is not an
account, player, character, room member, device, or transport channel group.

Starting a new session for an owner must not automatically invalidate other
sessions for the same owner. `OwnerKey` is a user-provided ownership label for
diagnostics, authorization, lookup, or user-maintained indexing. It is not a
framework uniqueness constraint.

If a game wants only one active session per account, it implements that policy
explicitly in server-side user code. A game may also associate several
independent `GameSessionKey` values with one business identity and assign them
product-specific roles. Lakona neither names nor interprets those roles.

Terminating one `GameSessionKey` does not implicitly terminate another. User
code applies cross-session policy when that is the desired product behavior.

## Session Directory

The framework session directory stores sessions by `GameSessionKey`, not by
owner or endpoint. It is framework infrastructure, not a user-authored
`Server.App` business directory.

Each session stores only its current connection id:

```txt
GameSessionKey
  -> connection id
```

Callback objects and callback contract types are not session state. When code
publishes through `IClientNotifications`, the framework resolves the session's
current connection notification channel and asks the generated endpoint
binders for the requested callback proxy. Any callback contract exposed by
that connection can therefore be used through the same session.

Binding a different active `GameSessionKey` to a connection id that already has
an active session binding is invalid. User code must explicitly terminate or
expire the old session before reusing that RPC connection for another game
session.

The session directory or a companion tracker must support connection-id lookup
so the RPC lifecycle bridge can mark sessions disconnected when an RPC
connection closes.

Do not keep `SessionEndpointKey` in the target model. A game session no longer
has framework-owned endpoint children.

## Game Server API

User-facing game server APIs must stay session-oriented:

```csharp
public interface ILakonaGameServer
{
    ValueTask<GameSessionKey> StartSessionAsync<TLifecycle>(
        string ownerKey,
        string connectionId,
        CancellationToken cancellationToken = default)
        where TLifecycle : class, IGameSessionLifecycle;

    ValueTask BindSessionAsync(
        GameSessionKey session,
        string connectionId,
        CancellationToken cancellationToken = default);

    ValueTask TerminateSessionAsync(
        GameSessionKey session,
        SessionTerminationReason reason,
        string? message = null,
        SessionTerminationOptions? options = null,
        CancellationToken cancellationToken = default);
}
```

Exact method names can evolve, but the public model must not require users or
generated hotfix proxies to pass endpoint names.

`ILakonaGameServer` is one complete session-management contract. Every method
is required: partial implementations that defer ordinary session operations to
default `NotSupportedException` methods are not supported. Tests may use
focused fakes, but each fake must state its unsupported operations explicitly
so missing production behavior fails at compile time.

## RPC Lifecycle Bridge

`Lakona.Rpc.Server` exposes neutral lifecycle hooks without referencing
`Lakona.Game`. `Lakona.Game.Server` registers an observer that turns RPC
lifetime into game session lifetime:

```txt
RPC session started
  -> game connection opened
  -> optional user lifecycle hooks

RPC session disconnected
  -> mark the game session bound to that connection disconnected
  -> publish one session-disconnected lifecycle hook
  -> recovery heartbeat publishes session-resumed after replay, or cleanup expires the session
```

Session disconnection, recovery, expiration, and termination are separate events:

- Disconnection means the current RPC connection was lost and the session may
  still resume before retention expires.
- Recovery means the existing session has a replacement connection and its recovery heartbeat has completed the replay step.
- Expiration means disconnected session state was removed by cleanup policy.
- Termination means an explicit framework operation invalidated the session and
  optionally published a terminal notice.

User lifecycle hooks receive game-level context, not `RpcSession` and not
endpoint names. Business presence policy belongs behind these hooks. Stable
framework code owns the lifecycle bridge and required-contract validation.
Generated and sample App code is a thin transport/serializer composition root;
the framework registers the lifecycle bridge as part of the default game-server
graph.

Replaceable presence, cleanup, room leave, and matchmaking decisions belong in
`Server.Hotfix` lifecycle classes such as `ChatSessionLifecycle`, not in App
lifecycle handlers, App runtime contract files, or `*LifecycleService` classes.

## Hotfix Lifecycle Contract

Session handlers implement the framework-owned `IGameSessionLifecycle` contract.
Select a handler when creating each session; there is no global default implementation:

```csharp
public interface IGameSessionLifecycle
{
    ValueTask SessionDisconnectedAsync(HotfixLifecycleCall<GameSessionDisconnectedRequest> call);

    ValueTask SessionResumedAsync(HotfixLifecycleCall<GameSessionResumedRequest> call);

    ValueTask SessionExpiredAsync(HotfixLifecycleCall<GameSessionExpiredRequest> call);
}
```

Implement it as a real C# interface on a class marked `[HotfixLifecycle]`:

```csharp
[HotfixLifecycle]
public sealed class GameSessionLifecycle : IGameSessionLifecycle
{
    /// <inheritdoc />
    public ValueTask SessionDisconnectedAsync(HotfixLifecycleCall<GameSessionDisconnectedRequest> call) => default;

    /// <inheritdoc />
    public ValueTask SessionResumedAsync(HotfixLifecycleCall<GameSessionResumedRequest> call) => default;

    /// <inheritdoc />
    public ValueTask SessionExpiredAsync(HotfixLifecycleCall<GameSessionExpiredRequest> call) => default;
}
```

Select the handler at the creation point:

```csharp
var control = await gameServer.StartSessionAsync<ControlSessionLifecycle>(ownerKey, connectionId);
var realtime = await gameServer.StartSessionAsync<RealtimeSessionLifecycle>(ownerKey, realtimeConnectionId);
```

Both classes implement `IGameSessionLifecycle` and carry `[HotfixLifecycle]`.
Generic overloads also support creating an unbound session, then binding it later.
An unbound session has no endpoint policy. Its first `BindSessionAsync` uses the
actual connection's policy and completes the same ticket and client acknowledgement
exchange as creating a bound session. Custom registries that support deferred
binding implement `IGameSessionEndpointBindingRegistry`. The original registry
contract supports creating and binding in one call and rebinding an established session.
The non-generic overloads intentionally select no business lifecycle handler;
they do not fall back to an arbitrary implementation. Framework-owned cleanup,
resume tickets and reliable delivery still run for these sessions.

Selection belongs to the logical session, not its connection. Recovery keeps the
same selection. Different sessions for one owner may select different handlers,
and multiple sessions may share one generation-owned handler instance. Keep
per-session state in business Actors or stable session data, not handler fields.

The framework stores only a stable identity derived from the implementation's
assembly simple name and full type name. It does not retain Hotfix Types,
instances, delegates or closures in session bindings. Callbacks resolve that
identity in the active execution generation under a lease. Creation rejects a
handler absent from the published generation. Publication atomically rechecks
all live selections and pending expiration callbacks against the candidate;
removing or renaming a referenced handler rejects the update. End the affected
sessions and drain callbacks before removing it. Changing the implementation
without renaming it updates existing sessions at their next callback.

Expiration keeps the binding until callback processing finishes, even though the
session record was already removed. Termination, creation rollback and session
removal release bindings. A failed termination of an already expired session
must preserve the binding until its pending expiration callback finishes.
These process-local bindings share the session owner's
lifetime and do not imply recovery across owner process restarts.

The framework infers contracts from implemented interfaces; the attribute takes
no contract argument. Normal interface implementation enables IDE navigation,
Find Implementations, Rename, and compiler signature checking. Interfaces with
`HotfixLifecycleCall<TRequest>` parameters declare lifecycle contracts: every method must accept one
by-value `HotfixLifecycleCall<TRequest>` and return `ValueTask` or
`ValueTask<TResult>`. `LAKONA20059` rejects missing or malformed contracts.
Multiple lifecycle interfaces on one class are bound independently; inherited
interface methods and explicit implementations are supported. Duplicate
implementations of a general lifecycle contract prevent publication.
`IGameSessionLifecycle` is selected per session and explicitly allows multiple
implementation classes; it is not registered as a unique global contract. No method attributes or
numeric IDs are required; these callbacks are local interface calls, not RPCs.
Unrelated interfaces such as `IDisposable` are not lifecycle contracts.

`SessionDisconnectedAsync` is published after an RPC connection bound to a game
session is marked disconnected. `SessionExpiredAsync` is published after cleanup
removes a stale disconnected game session. `SessionResumedAsync` runs once per
committed replacement binding, after a heartbeat identifying the same session
completes the reliable replay step, and before that heartbeat returns. Initial
login, failed binding, mismatched heartbeats and lost reliable continuity do not
produce a resumed callback. A replacement may precede detection of the old
connection disconnect. Repeated heartbeats do not repeat the notification.
All three methods are invoked directly on
the selected handler's generation-owned `IGameSessionLifecycle` instance while holding a
runtime lease. User-authored hotfix implementations and their interfaces share the same `HotfixLifecycleCall<TRequest>`
signature. Disconnect may be temporary while the session is still recoverable;
expiration means the old session has been removed and can no longer resume.
The expiration scan accepts cancellation until the registry hands off a batch.
After handoff the cleaner finishes every ticket revocation and releases lifecycle
bindings even during shutdown. Custom ticket stores must bound their own work.
A failed revocation suppresses that session's callback and is reported after
the remaining entries have been processed. Expiration callbacks are cancellable.
Shutdown can skip pending callbacks, and later scans do not replay them.
Explicit termination does not produce an expiration callback. All callbacks
must check the exact session identity before modifying current business state,
because another session for the same owner may already exist.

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

These notifications are independent of the reliable push setting: session
recovery exists with or without reliable delivery. Replay completion means
the gateway finished sending the missing suffix. A
resumed handler may send new notifications after that step. Callback failures
are logged and contained; they do not roll back recovery or automatically retry.
A disconnected replacement that never reaches the recovery heartbeat produces
no resumed callback. These hooks are in-process notifications, not durable events.

`HotfixLifecycleCall<TRequest>` contains only `Request` and marks lifecycle
contract signatures. It has no services, actors, game server, connection or
current-session properties and does not implement `IHotfixCallContext`. Inject
`ActorAccess`, `ILakonaGameServer` and business services through the constructor;
the framework keeps the implementation's generation alive until the call ends.

All three request types carry framework session state only:

- `OwnerKey`: the game session owner key, such as a player id.
- `SessionId`: the framework session id.
- `ConnectionId`: the disconnected/expired connection, or the replacement connection for recovery.

Product policy still belongs in hotfix code, where it can map the session event
to presence, room, matchmaking, or other business cleanup.

## Handshake Gate

No business RPC dispatch occurs before `ClientHello` / `ServerHello`
completes. Handshake failure rejects the connection before user hotfix service
code runs. `ServerHello` reports the selected protocol version plus
server-owned reliable-push and heartbeat policies. Game handshake v2 reports
whether reliable push is enabled. A ticketed v2 `ClientHello` appends the
nonnegative 64-bit `LastReceivedSequence` after the ticket. An initial hello
omits the cursor. The v2 reply omits the legacy push ACK flag. Reliable
endpoints reject v1. Best-effort endpoints still accept v1 and reply in
the original format. The RPC envelope remains v1.

Every game endpoint owns a finite active-connection budget and a smaller
pending-handshake budget. RPC hosting performs the atomic active-connection
admission before Session construction. Game hosting then acquires a
connection-scoped pending-handshake lease and starts the endpoint's exact
handshake deadline. A full budget rejects the new transport immediately; it
never creates another unbounded wait queue.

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

A successful handshake moves the lease to `Established`, cancels its deadline,
and releases only the pending-handshake slot. Timeout cancels the RPC Session
and releases the pending slot. Disconnect, timeout, and handshake completion
may race, but exactly one transition releases each slot; the RPC host releases
the active-connection slot only after Session cleanup completes. Reaching a
deadline while handshake work is still running cancels that work and does not
publish a successful `ServerHello`.

These are RPC connection limits, not Game Session retention limits. A completed
Game Handshake does not create a maximum connection lifetime, and a resumable
Game Session may outlive the RPC Session as described below. Configuration and
defaults belong to [endpoint configuration](./configuration.md#endpoints).

Handshake payloads are framework-internal Lakona.Game messages. They are
encoded with `LakonaInternalCodec`, not with the endpoint-selected business
serializer. Framework-internal payloads stay on `LakonaInternalCodec`; the
endpoint business serializer is not part of the default framework handshake and
begins only at business RPC payloads after handshake succeeds.
`LakonaInternalCodec` is also separate from the fixed MemoryPack serializer
used for node-to-node cluster, notification-relay, and remote Actor payloads.

`LakonaInternalCodec` is the framework-owned v1 payload codec for
Lakona.Game control messages. It covers `GameClientHello`, `GameServerHello`,
`GameHeartbeatRequest`, `GameHeartbeatReply`, `GameSessionEstablished`,
`ReliablePushMetadata` and `SessionTerminationNotice`. New Lakona.Game
framework-internal payloads must add an explicit codec kind and layout instead
of routing DTOs through endpoint `IRpcSerializer`.

Lakona.Game control payload layouts are a package-set contract. This early
framework does not support mixing old and new Lakona.Game protocol packages in
one deployment; update the generated client, client runtime, abstractions, and
server runtime together.

`Lakona.Game.Abstractions` must remain free of concrete serializer package
dependencies such as `Lakona.Rpc.Serializer.Json`,
`Lakona.Rpc.Serializer.MemoryPack`, `MemoryPack`, or
`MemoryPack.Generator`. Framework-control DTOs must not require user projects
to add JSON converters or MemoryPack attributes. Malformed framework-internal
request payloads are protocol-level bad requests (`RpcStatus.BadRequest`), not
business failures.

Service id `0` is reserved for Lakona.Game framework-internal calls and
notifications. Generated business RPC contracts must use positive service ids
outside that reserved range.

Business RPC before a completed handshake is rejected with a structured
`HandshakeRequired` failure. The framework handshake negotiates the protocol
and server-owned delivery, heartbeat, and recovery policies. During recovery,
the generated Game client presents a ticket and receive cursor. The server
reports whether the existing session can resume.

Endpoint transport, endpoint serializer,
server node identity, server time, runtime, platform, game-version, build, and
capability metadata are application concerns and are not part of the default
framework handshake unless they gain concrete framework behavior.

## Framework Heartbeat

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

Game heartbeat is a framework RPC, not a business service method. Generated
`LakonaGameClient` starts one heartbeat loop after the handshake succeeds.

The heartbeat request does not carry the full `GameSessionKey` owner identity.
After the generated client starts a framework session, heartbeat carries the
client's `SessionId`. The server treats heartbeats
without session identity as connection-only heartbeats. Only a matching
session identity on a binding with a replay hold triggers replay. Generated
clients own the immediate recovery heartbeat and the periodic loop.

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

The default heartbeat policy uses a 15 second interval and 45 second timeout
unless the resolved server policy says otherwise.

`Lakona:Heartbeat:Interval` and `Lakona:Heartbeat:Timeout` are the only client
heartbeat policy for Game connections. Every connection, including recovery,
uses the policy returned by its server handshake. `LakonaGameClientOptions`
does not inherit `RpcClientOptions` or expose `KeepAlive`; its internal RPC
client leaves active KeepAlive probing disabled. Standalone RPC clients retain
their independent KeepAlive configuration. Passive Ping/Pong handling remains
available on Game connections.

The Game interval is the delay before the next heartbeat request; the timeout
bounds that request, including local response dispatch. Pausing an engine's
dispatch context can therefore consume the timeout even after a response has
arrived. Development environments can increase the server heartbeat timeout
to tolerate bounded pauses. Increasing it also delays detection of a silent
peer. Heartbeat failure still triggers automatic recovery; the session resume
window separately limits recovery after disconnection.

Heartbeat request and reply payloads are encoded with `LakonaInternalCodec`.
They do not require JSON converters, MemoryPack formatters, or generated
business contract DTO metadata.

Heartbeat replies report framework session status:

- `Ok` confirms an anonymous keepalive or a matching committed binding.
- `StateLost` rejects a missing or mismatched binding for this client. The
  session may still be active on a replacement connection.
- `Terminated` reports a terminal server-side outcome.
- `StateRefreshRequired` requires a fresh application snapshot before continuing.

### Game Client Lifecycle

`LakonaGameClientLifecycle` coordinates connection, recovery, and disposal for
the generated Game client. It composes `LakonaGameClientCore` for session,
heartbeat, and reliable-push state. The initial `ConnectAsync` synchronization
context is retained across replacement RPC connections. Recovery completes its
replay heartbeat before reporting the new connection as recovered.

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

The generated client's `ConnectionState` is a synchronized
`LakonaGameConnectionState`, independent of `Snapshot.Phase`:

| State | Meaning |
| --- | --- |
| `Created` | Initial connection has not started. |
| `Connecting` | Initial transport connection and Game handshake are in progress. |
| `Connected` | The current connection completed Game initialization or recovery confirmation. |
| `Reconnecting` | Recovery is pending or in progress, including waiting for the stopped generation to drain, backoff, handshake, and recovery confirmation. |
| `Disconnected` | Recovery was unavailable, rejected or expired, or reliable-push cursor storage failed. |
| `Disposed` | Disposal has started; the client cannot be used again. Await `DisposeAsync` for cleanup completion. |

`IsConnected` is exactly `ConnectionState == LakonaGameConnectionState.Connected`.
`ConnectionStateChanged` reports transitions using `LakonaGameConnectionStateChange`
with `PreviousState` and `CurrentState`. Subscribe before `ConnectAsync` and read
`ConnectionState` to render the initial state. Subscribing does not replay state,
and setting the same state does not produce another notification. Each transition
captures its subscribers; removing a handler prevents future transitions from
capturing it, but already queued notifications can still call it.

Notifications are serialized in transition order outside lifecycle locks.
The default scheduler uses the thread pool independently of RPC message
dispatch. Single-threaded clients post to their host loop. Marshal UI
work to the engine's main thread and ignore notifications from a replaced client
owner. The payload describes a past transition; the property may already report
a newer state. Subscriber exceptions are isolated and logged under
`Lakona.Game.Client.Connection`; subscribers must not block or use `async void`.
Connection, recovery, and disposal do not await state subscribers. `Disposed`
can be notified before cleanup completes; await `DisposeAsync` for completion.
The existing `Disconnected` event continues to report terminal recovery failure,
with no ordering guarantee relative to asynchronous state notification delivery.
It invokes subscribers in registration order. An exception from a subscriber
or its logger cannot suppress the remaining subscribers or change disposal.

Connection state is queried on the current RPC generation, so a locally stopped
runtime is visible as `Reconnecting` even while its terminal event is waiting for
queued work to drain. Transport-driven recovery starts through that existing
event; a heartbeat failure can independently request recovery and stop the old
runtime. State queries do not initiate recovery or change event timing. Previous-generation
cleanup cannot change the replacement's state. Initial connection failure or
cancellation follows the existing automatic disposal path to `Disposed`, with
the exception and `Snapshot.Failure` carrying the failure information.
The first failure is visible before candidate cleanup finishes. Starting the
transport reports `ConnectFailed`. After transport startup, a failed Game hello
(including protocol validation) reports `HandshakeFailed` instead of the earlier
`ConnectFailed`. Cleanup errors are logged separately. A recovery rejection
committed before the deadline remains final even if disposal outlasts the window.
A rejection arriving at or beyond the deadline cannot replace expiration.
The existing `Api` proxy-access boundary during ordered draining is preserved;
obtaining or retaining a proxy does not prove that its connection is still usable.

`Connected` does not imply business authentication, an active session, or completed
game-state synchronization. Continue using business responses and `Snapshot`
for those decisions. Connection state and session phase are not a combined atomic
snapshot. A query reports locally known state, not remote liveness or a guarantee
that a subsequent RPC will succeed. Business code should query the generated
client rather than retaining `options.Transport`, which may refer to an old
generation after recovery.

For a recovery-capable client, pass a factory that creates a fresh configured
transport for each connection generation:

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
`ConnectionStateChanged` before connecting and queue UI work for the main thread;
an existing presenter may also query `ConnectionState`. Keep resumable game state while
`Reconnecting`, and offer a fresh connection/login path after terminal recovery
failure. The bundled [Game Client Integration Skill](../skills/lakona-integrate-game-client/SKILL.md)
provides the implementation workflow and a Unity presentation example.

Disposal cancels and joins initial connection work as well as recovery before
releasing shared state. Concurrent disposal callers await the same cleanup.
For generated facade and callback wiring, see
[RPC Source Generation](rpc/source-generation.md#project-configuration).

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

For eligible sessions, network errors, heartbeat RPC failures and heartbeat
timeouts start framework-managed recovery. The generated client keeps
the same `LakonaGameClient`, `Api`, service proxies, and callback receivers while
it replaces the internal RPC connection. A framework-only opaque ticket is sent
in the handshake; business RPC contracts do not carry resume identity. Calls
already assigned to the failed connection fail and are never replayed
automatically.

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
and then runs; the new failure is not discarded. Results from a retired heartbeat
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
        E-->>C: StateLost, RefreshRequired, or Terminated
    end
```

Session establishment uses a reserved framework notification followed by a
reserved acknowledgement. Both first-binding paths wait for the client to apply
the session identity and opaque resume ticket before committing the binding.
The registry keeps the reserved connection hidden from session lookups while the
acknowledgement is pending. It commits the reliable-push policy and serializer
profile with the first binding. A candidate disconnect before the first commit
invalidates that attempt and leaves the unbound session available for retry.
On failure the framework revokes the provisional ticket and releases the
reservation. If the client might already have received the ticket, the server
closes that connection so a late acknowledgement cannot confirm a later attempt.
A session created by the same call is removed. A session created
earlier retains its key, items and lifecycle selection, so its owner can retry
on another endpoint. A recovery handshake checks its original ticket again
under the binding reservation. A successful recovery uses that ticket and
skips the first-binding notification.

Binding preparation checks the disconnect resume deadline under the same state
lock as the reservation. At or after that deadline, every binding entry point,
including business `BindSessionAsync`, rejects the attempt before changing any
connection mapping or clearing the deadline. Cleanup only reclaims expired
state; delaying its scan cannot extend recovery eligibility. Custom registries
must enforce this check at reservation time, not only during a resume lookup.
A reservation acquired before the deadline can still commit afterwards. If it
fails or is canceled, rollback restores the original deadline, which may already
be expired. An unbound session has no disconnect deadline, so delayed first
binding and retries after failed first establishment remain available.

During preparation, the old connection remains reserved to that Session so its
disconnect event is still observed and it cannot be rebound to another Session.
The replacement remains hidden until commit. The previous outbound binding is
usable only while its connection remains connected. Rollback uses the old
connection's latest state; it never revives a disconnected connection or restarts
the resume window from rollback time.

| Event during preparation | Completion | Result |
| --- | --- | --- |
| Old connection stays connected | Rollback | Restore the old binding. |
| Old connection disconnects | Rollback | Remain disconnected with the original disconnect deadline. |
| Old connection disconnects, replacement stays connected | Commit | Use the replacement; late old disconnects do not affect it. |
| Replacement disconnects | Commit | Reject commit; rollback can still restore a connected old binding. |
| Session terminates or is removed | Rollback | No effect; terminal or removed state wins. |

Commit, removal, termination, and expiration release the old connection's
reservation. Repeated disconnect notifications are ignored after the first
observation. These rules also apply when preparing a binding to the same
connection ID: disconnecting that connection invalidates both the prepared
binding and the rollback target.

Recovery retries the same endpoint until the negotiated resume deadline. It
either returns to `Active` or reports `StateLost`, `RefreshRequired`, or
`Terminated`; it never reports success after continuity is lost. Client options
must use the transport-factory constructor so every connection generation gets
a fresh transport.

The client fixes one deadline when it accepts a connection failure. Waiting for
an earlier recovery or connection cleanup, retry delays, connection setup,
handshake, and the recovery heartbeat all consume that same window. A new
attempt does not reset it. At expiry the client reports `StateLost` and
`Disconnected` once, with a `TimeoutException`, and cancels outstanding recovery
I/O. It reports this result without waiting for transport cleanup to finish.
Cleanup remains owned by the client and `DisposeAsync` joins it; custom
transports must honor the cancellation and cleanup contract.

A throwing cancellation callback cannot skip the remaining cleanup or suppress
the terminal recovery event. All callers of `DisposeAsync` observe the same
result after cleanup, including cancellation errors and any later disposal
failure. Explicit disposal alone never publishes a recovery failure.

Publishing the recovered connection ends its deadline immediately, even while
the old connection is still being cleaned up. A late reply or session notice
cannot publish an expired candidate or revive its session. Disposal cancels
recovery without reporting a timeout. The C# generated client's
`SessionResumeWindow` stays at the last published value while a replacement
is pending. The replacement uses its own heartbeat timeout for confirmation.
Rejection or expiration leaves the previous window intact. Only publication
selects the new window for the next disconnect.
Deadline waits and retries use the same
injected recovery scheduler; the default scheduler uses the system UTC clock.

Retry scheduling uses bounded exponential backoff with jitter through an
injectable recovery scheduler so tests can advance time deterministically.

## Business Session State

The framework owns `GameSessionKey`, connection bindings, resume tokens, reliable
push protocol state, route indexes, and transport connection state. Business
code owns account, player, character, room, and device policy.

Notification admission reports `StateLost` when a well-formed opaque locator
names an exact gateway incarnation that has been committed out of the current
cluster. This is distinct from malformed/foreign `RouteNotFound`, callback
absence, bounded `Backpressure`, and an authority/transport `Failed` result.
The framework does not redirect state owned by the lost process.

### Session Items

Session items are server-side session metadata for latency-sensitive cached
metadata. They are not durable business state.

Only scalar values supported by `GameSessionItemValue` are valid: `string`,
`Int64`, and `Boolean`. Valid examples include `roomId`, `matchId`, a
product-defined session role, an associated session id, and membership
generation after authoritative validation.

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
error, not a client business rejection.

Session items are never serialized to clients or shared RPC DTOs. They are not
framework uniqueness constraints and must not be emitted as metric tags.

Hotfix calls receive `CurrentSessionItems` as an immutable per-dispatch
snapshot captured before the hotfix method runs. Mutations through
`ILakonaGameServer` do not update that snapshot. Use `GetSessionItemAsync` for
fresh reads later in the same call.

The in-memory registry publishes a new immutable item snapshot only when an
item changes. Repeated request reads for an unchanged session reuse the same
snapshot and do not copy the item dictionary. Session, connection, callback,
and terminated-connection indexes remain coordinated during bind,
disconnect, termination, resume, and expiration; high-frequency reads and
heartbeats synchronize only the affected session.

Cached items must not bypass route freshness. A cached room id may choose an
actor key, but generated selectors still resolve placement. No node lease or
epoch exempts a call from that resolution.

Games that need one player-level session aggregate should keep it in a business
actor such as `UserActor`, not in `Server.App` transport helpers. For example,
Agar's `UserActor` is the authority for player session policy and may store
business values such as player id, associated session ids, connection
generations, current room, match ticket, seat, and online state.

Business actors must not store callback objects, `RpcSession`, transport
objects, endpoint names, or framework callback binding containers. Framework
lifecycle requests identify the affected session and connection so Hotfix
lifecycle code can update business state without holding transport objects.

When business code groups several framework sessions, each session remains
independent. If losing one should affect another, the business actor applies
that product policy.

## Gate / Watchdog / Agent

Gate / Watchdog / Agent is a recommended composition pattern, not a framework
class. It separates connection ownership, admission policy, and player-facing
state so each role can fail and scale independently.

In this example, *control* and *realtime* describe application traffic roles.
They are not Lakona Session types, configuration values, identity fields, or
routing semantics.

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
| Gate | Maintain client connections and forward messages. No business logic. | No | Process loss invalidates its Game Sessions; Agent business state may survive. |
| Watchdog | Authenticate, create or bind Agent, then exit the call chain. | Transient | Affects only new or resuming connections. |
| Agent | One-to-one player service. Holds session-facing state. | Yes | Affects only that player. |

Gate keeps framework session and reliable-push state in process while business
state lives behind Agents or actors. Resuming the same Game Session requires
the original Gate owner to survive. Reconnecting to another Gate returns
`StateLost`; the application must authenticate and establish a new Game Session,
then refresh business state from its authority. See
[Reliable Push And Resume](#reliable-push-and-resume) for the recovery contract.
For low-latency games, the realtime channel shown above is a separate connection
and session.

The two channels shown above use independent RPC sessions. Losing one does not
directly change the other unless user business code links them and applies that
policy.

Lakona mechanisms for the pattern:

| Need | Mechanism |
| --- | --- |
| Gate TCP/WebSocket listener | endpoint configuration and RPC server hosting |
| Gate to Agent routing | generated typed Actor routing |
| Watchdog auth and session bind | user auth plus `ILakonaGameServer.StartSessionAsync` |
| Agent per-player state | actor runtime with per-player `ActorId` |
| Reconnect to the owning Gate | endpoint-scoped ticket in the framework handshake |
| Realtime channel | KCP endpoint plus separate `GameSessionKey` |
| Reliable delivery | gateway replay buffer and client inbox |
| Server-initiated disconnect | `ILakonaGameServer.TerminateSessionAsync` |

## Server-Initiated Termination

When the server must remove a player from an active session, treat it as a
terminal lifecycle transition, not as a raw transport close.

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
    G-->>C: Best-effort SessionTerminationNotice
    alt Notice completes before timeout
        C-->>G: Delivery outcome
    else Notify timeout or delivery loss
        Note over G,C: Terminal state remains authoritative
    end
    G->>R: Cancel exact connection-lifetime lease
    R-->>G: Transport closed and active slot released
    alt Terminal retention disabled
        G->>S: Remove session, indexes, and ticket now
    else Terminal retention enabled
        G->>S: Retain outcome only to existing resume deadline
    end
```

Recommended flow:

1. The Agent or server policy decides the session must end.
2. Server code calls `ILakonaGameServer.TerminateSessionAsync`.
3. Lakona marks the session terminal before notifying the client, so new
   business work for that session is rejected deterministically.
4. Lakona sends a fixed `SessionTerminationNotice` directly through the
   framework-owned notification channel for the RPC connection currently bound
   to that `GameSessionKey`. Framework lifecycle notifications do not depend on
   an application RPC service or business callback binder.
5. Lakona waits only up to `SessionTerminationOptions.NotifyTimeout`, then
   cancels the exact RPC Session through its connection-lifetime lease. The RPC
   host disposes the transport and releases the active-connection slot.
6. With `KeepTerminalStateForResume=false`, the Session, reverse mappings, and
   ticket are removed immediately. With retention enabled, framework recovery
   returns the terminal outcome only until the existing Game Session resume
   deadline.

The caller cancellation token applies only before the terminal registry commit.
After that commit, best-effort notification, connection close, and lifecycle
publication run under framework-owned cleanup cancellation so caller
cancellation cannot leave a terminal Session attached to an open connection.
The captured connection is closed before termination lifecycle handlers run;
replay buffer cleanup waiting for an in-flight send cannot delay the close that unblocks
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

Retained terminal outcomes use the Game Session Resume Window; they do not have
a separate retention setting. A Session terminated while already disconnected
keeps the earlier deadline when it is sooner. Once the exact deadline is
reached, recovery reports `StateLost` even before the next cleanup scan. The
mandatory framework cleanup later removes the Session, terminal connection
index, and opaque ticket without publishing a second business
`SessionExpiredAsync` event.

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
`SessionResumeStatus.Terminated` or another terminal outcome during
resume/login.

## Reliable Push And Resume

Reliable push resolves the requested callback proxy from the live connection
for a `GameSessionKey`. Framework recovery may rebind a disconnected game
session to a new RPC connection when the endpoint-scoped ticket and retention
policy allow it.

The generated client's framework handshake is the only client-facing Game
Session recovery entry point. Its resume ticket is opaque, must not reveal
`GameSessionKey`, and must not become business identity. Business code neither
accepts raw Game Session recovery credentials nor invokes a parallel resume
service. Product authentication and authoritative player-state checks remain
business operations after framework recovery; they may terminate or replace a
Session through `ILakonaGameServer` when product policy requires it.

The resume ticket is scoped to the exact endpoint recovery identity,
including transport, serializer, listener address/path, delivery policy, and
exposed RPC-service set. Presenting it to another endpoint returns `StateLost`.

Reliable push is an explicit endpoint policy. Business code publishes through
the same notification API whether reliability is enabled or disabled. When
enabled, the gateway sequences notifications and keeps a rolling replay
history. Disabled endpoints send best-effort callbacks without replay.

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
for another gateway. Cross-owner recovery requires more than shared storage.

The public keys and defaults belong to
[Configuration](./configuration.md#session-resume) and
[endpoint configuration](./configuration.md#endpoints).

### Live delivery and replay history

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

For example, a long RPC can publish 1,800 changes as the producer queue
drains. With a 256-record history and enough byte capacity, the gateway
retains 1,545 through 1,800. Cursor 1,544 can recover all 256. Cursor 1,800
needs no replay. Cursor 1,543 is missing one record beyond the window.

The producer queue has its own limits. A tight loop can still receive
`Backpressure` before sequencing. Check admission on every call. Combine
replaceable state changes into a snapshot or pace bounded batches. Preserve
events that must survive process loss in authoritative storage.

### Recovery decision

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

### Client receipt and application state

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


The built-in registry and replay history are process-local. Seamless built-in session
recovery therefore requires gateway affinity. Owner restart or reconnecting to
another gateway returns `StateLost`; built-in recovery does not redirect or
pretend that lost pending state was replayed.

After state loss, the application must re-establish business state from its
authoritative data through the normal authentication and session establishment
flow. This creates a new session; it does not continue the lost session's push
sequence or recover its pending notifications. The resume-ticket store and
replay buffer are internal implementation contracts. Replacing the public
session registry alone does not persist tickets and pending messages or
transfer the exact gateway incarnation encoded in the session locator.

A custom `IGameSessionRegistry` that supports reliable recovery must implement
`TryMarkReliableReplayReadyAsync`. It must atomically verify the committed
connection ID and clear the replay hold for that binding. The default
implementation throws `NotSupportedException`. Heartbeats with no recovery
hold do not require this operation. The existing `MarkReliableReplayReadyAsync`
method remains available to its callers.

Business services and `ILakonaGameServer` do not expose replay controls.
The server owns retention limits. The client follows the selected endpoint
policy and recovery outcomes.

Business notification APIs should express the intended session target and let
the framework resolve delivery:

```csharp
var status = clientNotifications
    .ForSession<IPlayerCallback>(sessionKey)
    .OnMatchmakingStatus(update);
```

Hotfix call contexts deliberately do not expose the current RPC connection's
callback proxy. A notification emitted from an RPC handler follows the same
session-oriented path as one emitted from an Actor, timer, or application
module. Before `StartSessionAsync` establishes a Game Session, business RPC
uses its response DTO; connection-scoped server push is not a parallel Game
notification interface.

`ForSession<TCallback>` returns a readonly value-type target. Source generation
adds the callback contract's notification methods as synchronous admission
extensions, so normal publication does not allocate a target object or require
`await`, a cancellation token, a capturing lambda, `DispatchProxy`, runtime
method reflection, or argument lists. Local best-effort delivery keeps the
typed payload and does not serialize merely to rediscover the selected method.
Reliable and remote delivery materialize the bounded command payload required
for replay or cluster transport.

### Synchronous Notification Admission Is Intentional

The synchronous generated notification interface is a deliberate throughput
decision. Room and other high-frequency broadcast paths must be able to enqueue
many per-player pushes without awaiting session-owner resolution, remote
backpressure, or one network round trip per notification. Synchronous here
means only local bounded-queue admission; actual callback delivery remains
asynchronous framework work.

Keep accepted payloads read-only. Admission may retain the original object,
including arrays, nested collections and pooled memory. The generated call
does not promise a snapshot at admission. The encoder reads the payload later
and replay uses the resulting bytes. There is no general signal that a caller
can now reuse borrowed storage. For example, copy a pooled segment with
`payload = buffer.AsSpan(0, length).ToArray()` before enqueueing it. Copy nested
mutable data too. A single immutable snapshot can be shared across recipients.
On rejected admission the producer retains ownership.

`Accepted` therefore remains a local admission result. Delivery, owner lookup,
replay record creation, callback availability, and transport failure may all
occur after it returns. Request-associated delivery is checked by the response
publication barrier before that RPC completes. Detached publication reports
later failures through diagnostics. Process-local queue or replay history can
still disappear with a failed process; admission is not durable delivery.

Do not change the default generated notification methods to return
`ValueTask<ClientNotificationStatus>` merely to strengthen the meaning of
`Accepted`. Such a change requires a separate measured decision covering Room
throughput, suspended work, queue growth, tail latency, and failure behavior.
An owner-confirmed admission mode must be a clearly named opt-in interface or
delivery class and must not silently change the synchronous contract.

Publication returns synchronously after admission to a bounded framework queue.
The queue is FIFO per `GameSessionKey`, while different sessions drain
independently so a slow client does not stall unrelated clients. One short-lived
drain owns a session's current burst; the framework does not create one
`Task.Run` per notification. Once admitted, the framework owns route resolution,
reliable sequence assignment, serialization, and the actual callback send.

Clustered delivery additionally bounds the total pending commands
per process. Admission returns `Backpressure` when either the per-session or
process-wide capacity is full. Remote commands are grouped by the exact gateway
incarnation and `GameSessionKey` (both owner key and session id). The producer
waits for each remote reply before taking the next command for the same session.
Even a backlog cannot feed a second command into that batch. The default now
flushes immediately. Set `Lakona:Notifications:BatchWindowMilliseconds` to `10`
to retain the previous delay. A positive window can combine concurrent inputs
for the same key at the dispatcher, at the cost of delaying isolated sends.
Immediate delivery may increase the instantaneous RPC rate. It preserves FIFO,
the per-session reply barrier and the existing wire format.

The target defaults are 256 pending commands per session
and a provisional, configurable 65,536 pending commands per process; the latter
must be confirmed by Room fan-out measurements and never becomes unbounded.
`MaximumBatchSize` and `MaximumBatchBytes` also flush remote batches early.
A single command above the batch byte threshold is flushed alone, subject to the
final RPC envelope limit. Encoded notifications and remote batches additionally
reserve per-session and process byte budgets until actual delivery completes.
The replay buffer accounts for retained bytes until eviction or removal and
the last active delivery or replay releases the record. See the byte budget defaults
and accounting scope in [Configuration](configuration.md#notifications).
Local-owner delivery does not wait for the remote batch window. Short-lived
per-session drains preserve FIFO. A fixed session-affine worker pool is not
part of the contract and requires large-session-count measurements before
adoption.

Each remote batch has one reply barrier, so it contains only one session.
A slow recipient cannot hold another session's batch completion or the RPC
response waiting for that publication. The batch wire format is unchanged.
This isolation trades cross-session RPC coalescing for more independent calls;
fan-out can therefore use more CPU and allocations even when every recipient
is fast. Existing queue and byte budgets still bound admitted work.

Rejected admission must not retain an empty per-session queue without a drain
responsible for cleanup. Newly created queues rejected by process capacity or
shutdown are retired under their queue lock; concurrent enqueuers retry through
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

Every rejected notification increments
`lakona.game.notification.backpressure` on the `Lakona.Game.Session` meter.
Reason tags and their low-cardinality contract are defined in
[Observability](observability.md#instrumentation-scopes).

Batching changes only transport framing. It never deduplicates, overwrites, or
coalesces an accepted notification. Whether a newer state update supersedes an
older one is business policy and is not inferred from callback or payload type.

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

User-targeted notification policy remains business-layer responsibility in this
iteration. The framework does not own session kind or expose user-and-kind
targeting. Games may still keep business presence and product session policy in
a user actor. Reliable push record identity is derived inside the framework from
the captured callback command; applications do not choose reliable versus
immediate delivery per notification.

`ClientNotificationStatus` reports admission to the framework-owned delivery
pipeline. `Accepted` means the bounded admission module owns the notification;
in clustered hosting it has reserved both the per-session and
process-wide budgets. It does not mean that the client received it.
`Backpressure` means an applicable local budget is full and the framework did
not accept the notification. `Failed` may be returned when the notification
runtime is shutting down. Route lookup, callback availability, and transport
outcomes happen after acceptance and are reported through framework diagnostics
for detached publication. For a request-associated notification, a delivery
failure also prevents a successful response from overtaking it. When the route owner accepted
a reliable notification but its local callback is temporarily unavailable, the
owner retains the record for framework replay.

### Notification And Response Publication Order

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

The queue owns an in-flight command until its write finishes. A response
wait retains the target and completion result independently of the payload.
Reliable replay history has its own retention budget. Completed callbacks
are released as the response wait advances, including on failure and cancellation.

Each notification queue work item reports delivery completion, including remote
owner replies, failure, and shutdown. The response barrier waits these captured
items, not for the entire session queue to become idle, and never waits for client
business processing. A publication failure after the handler returns has its
own log entry and sanitized `InternalError` message. The operation may already
have completed. The framework never automatically retries the RPC.

A publication admitted ahead of replay while the hold is active returns
`Retained`. The rolling history holds the record for replay. This result also crosses the
remote batch protocol and cannot satisfy the response barrier. Business request
admission rejects `ReliableReplayPending` while framework recovery traffic remains enabled.
Generated clients complete an immediate recovery heartbeat before marking the
replacement connection recovered; periodic heartbeat scheduling resumes afterward.

## Validation Requirements

Tests and source scans should reject these patterns in generated projects and
framework-facing docs:

```txt
EndpointName
GameEndpointName
SessionEndpointKey
OnEndpointBound
OnEndpointDisconnected
OnEndpointExpired
RpcSession.Disconnected +=
```

Allow those names only in negative tests that verify they remain forbidden or
in release notes.
