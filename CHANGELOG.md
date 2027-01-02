# Changelog

This changelog records significant product and architecture milestones. Routine
maintenance and individual patch details are intentionally omitted, while the
date and package versions of important releases are retained.

## 2027-01-02 — Client recovery deadlines

**Key releases:** `Lakona.Game.Client 0.7.19` and `Lakona.Rpc.Core 0.16.23`.

- Recovery retries and expiry use fixed due times across delayed timer registration. Custom schedulers can adopt [absolute waits](docs/session.md) while existing relative schedulers remain supported.

## 2027-01-01 — Cluster ownership across restarts

**Key releases** include `Lakona.Game.Server 0.59.12` and `0.60.0`, `Lakona.Game.Clustering.Postgres 0.2.0`, `Lakona.Game.Clustering.MySql 0.2.0` and `Lakona.Game.Clustering.Redis 0.2.0`.

- A displaced process stays fenced after all its diagnostic rows expire. Existing clusters require an [offline Membership storage upgrade](docs/cluster.md#moving-from-membership-schema-1-to-schema-2) before restarting.
- [Cluster RPC v9](docs/cluster.md#cluster-rpc-composition) requires an exact host incarnation for Actor cleanup. Upgrade all nodes together and update custom directories to implement `ReleaseClaimAsync`.

## 2026-12-31 — Delivery, connection integrity and cluster ownership

**Key releases** include `Lakona.Rpc.Transport.Tcp 0.11.52`, `Lakona.Game.Server 0.58.2`, `Lakona.Game.Web 0.3.2`, `Lakona.Tool 0.46.1` and `Lakona.Hub 0.21.2`.

- Interrupted TCP writes close the stream before another frame can be sent. Canceling a queued request leaves the connection available.
- Actor calls retain their own retry evidence. Startup Actors dispatch only to confirmed replicas, and a replaced membership incarnation immediately loses admission when detected.
- Full packages start from their installed version. Concurrent Hotfix installs publish complete, verified directories. Client updates protect local edits and publish Web SDK files as a pair.

## 2026-12-23 — Multiple clients from Shared contracts

**Key releases** include `Lakona.Game.Web 0.3.1`, `Lakona.Rpc.Serializer.Json 0.11.47`, `Lakona.Tool 0.46.0` and `Lakona.Hub 0.21.0`.

- Shared contracts generate a browser module and editor declarations for JSON with tagged polymorphism and custom converters.
- The module supports standalone RPC and Game clients, socket factories, custom codecs, diagnostics, cancellation and session recovery with optional reliable push cursor storage.
- Tool and Hub add sibling clients, generate the Web SDK on creation and refresh it from Shared without starting the server. The Web template and JSON serializer pin System.Text.Json 10.0.16 for .NET Standard. Use a patched .NET 10 runtime for CVE-2026-128145 and CVE-2026-136570.

## 2026-12-21 — Single-threaded RPC and WebSocket support for Unity WebGL and compatible mini-game players

**Key releases** include `Lakona.Rpc.Core 0.16.15`, `Lakona.Rpc.Client 0.14.28`, `Lakona.Game.Client 0.7.2`, `Lakona.Rpc.Transport.WebSocket 0.11.56`, `Lakona.Tool 0.43.157` and `Lakona.Hub 0.18.50`.

- The WebSocket package now includes a UnityWebSocket bridge for players with a JavaScript WebSocket API. Existing `WsTransport` callers retain the same wire format. Godot, native clients and servers retain their .NET implementation.
- The player loop now drives message dispatch, keepalive, Game heartbeat, timeouts and automatic recovery. Single-threaded connections default to an eight-second startup deadline. Game clients share that budget between transport startup and Game hello.

## 2026-12-16 — Shared RPC contract discovery and Reliable Push recovery

**Key releases** include `Lakona.Game.Server 0.58.0` and `0.57.0`, `Lakona.Rpc.Core 0.16.14`, `Lakona.Game.Client 0.7.0`, `Lakona.Game.Abstractions 0.4.0`, `Lakona.Rpc.Client 0.14.26` and `Lakona.Rpc.Server 0.17.39`.

- **Breaking change in Game.Server 0.58.0.** Remove `[assembly: RpcContractAssembly(...)]` from Server.App. Set `<LakonaProjectRole>Shared</LakonaProjectRole>` in the contract project and rebuild Shared, App and Hotfix together. Server.App accepts local contracts and at most one directly referenced Shared project.
- **Breaking change in Game.Server 0.57.0.** Upgrade the Game packages and rebuild clients together. Reliable endpoints require Game handshake v2. Remove custom push ACK calls and DTOs. Session establishment keeps its acknowledgement. The RPC envelope is unchanged.
- Live sends continue when replay history rolls over. Existing `ReliablePush` count and byte limits bound history. Reconnect with a cursor to recover missing pushes. Handle `RefreshRequired` by starting a fresh session and loading authoritative state. The notification queue still reports `Backpressure` on admission failure. Publication failures after RPC execution indicate the operation may have completed.

## 2026-12-14 — Required Hotfix manifests and explicit App contracts

**Key releases:** `Lakona.Game.Server 0.56.1`, `Lakona.Rpc.Core 0.16.13`, `Lakona.Game.Testing 0.3.111`, `Lakona.Tool 0.43.153` and `Lakona.Hub 0.18.44`.

- **Breaking change.** Declare each shared RPC assembly with `[RpcContractAssembly]` and rebuild App and Hotfix together. The host requires a compiler-generated manifest paired with its ServerApp. A rejected reload keeps the active generation running.
- RPC binders and Hotfix proxies share the App's contract selection. Embedded hosts pass one App assembly to `BuildAsync`. Custom hosts pass `requiredServiceContracts` in place of the removed `IHotfixRequiredServiceContracts` provider.
- The host and in-process cluster tests check App requirements, collectible type boundaries and component dependencies before Hotfix configuration runs. Invalid initial contracts fail `BuildAsync` before any root resource registration.

## 2026-12-13 — Hotfix contract discovery and reproducible game projects

**Key releases:** `Lakona.Game.Server 0.54.21`, `Lakona.Tool 0.43.149`, `Lakona.Hub 0.18.40` and `Lakona.Rpc.Transport.Kcp 0.11.70`.

- Hotfix builds embed a versioned contract manifest and report missing or mismatched RPC implementations at compile time. The host binds generated Actor IDs.
- Unity, Tuanjie and Godot starters separate login from gameplay. `lakona-tool run` starts the server with live Hotfix tuning. Five Unity samples restore source-matched packages from manifests. Generated projects keep a complete dependency snapshot.
- The Windows KCP listener keeps accepting players after a client exits. The generated arena pauses when the last player disconnects and releases offline player state when the session expires.

## 2026-12-08 — RPC service selection in new projects

**Key releases:** `Lakona.Game.Server 0.54.20`, `Lakona.Tool 0.43.144` and `Lakona.Hub 0.18.35`.

- The starter endpoint uses `"RpcServices": ["*"]` to expose new client RPC services automatically. Existing endpoints can opt in or keep their explicit service lists.
- Endpoints can use `ExcludeRpcServices` to reserve services such as battle for a dedicated listener while the main listener picks up new services automatically.

## 2026-12-06 — Arch Linux Hub packages

**Key releases:** `Lakona.Hub 0.18.30`.

- Lakona Hub ships a native x64 package for Arch Linux and derivatives such as Omarchy. Users can install it with pacman and update from Hub.

## 2026-12-05 — Remote Actor failure reporting

**Key releases:** `Lakona.Game.Server 0.54.19`.

- Cluster protocol v8 distinguishes remote Actor execution failures from unreachable nodes. Callers can handle these outcomes by exception type and status.

## 2026-11-20 — Inline RPC payloads

**Key releases:** `Lakona.Rpc.Core 0.16.12` and `Lakona.Game.Server 0.54.18`.

- Opting into DTO logging adds a redacted snapshot to the request, completion, or notification event. `LoginToken` is redacted by default.

## 2026-11-18 — Readable RPC logs and cross-platform server packaging

**Key releases:** `Lakona.Rpc.Core 0.16.11`, `Lakona.Rpc.Client 0.14.23`,
`Lakona.Rpc.Server 0.17.36`, `Lakona.Game.Server 0.54.17`,
`Lakona.Tool 0.43.140`, and `Lakona.Hub 0.18.22`.

- Notification logs identify the callback contract and method. Standalone RPC records call metadata by default.
  To retain body diagnostics, enable `PayloadLogging.IncludePayload` and Trace.
  Requests, responses, notifications and typed replay use bounded, redacted snapshots.

- Request, response and DTO logs display contract/method names across generated
  clients, registered server handlers and named cluster protocols. Numeric IDs
  remain available and unnamed descriptors retain their numeric fallback.
  Names are local metadata prepared at registration or static initialization;
  wire formats and existing two-id constructors remain compatible.
- Linux full server packages built on Windows preserve execute permissions
  for the native entry point and the runtime dump utility.

## 2026-11-17 — Application RPC logging and opt-in DTO snapshots

**Key releases:** `Lakona.Game.Server 0.54.12`, `Lakona.Rpc.Server 0.17.31`,
`Lakona.Rpc.Client 0.14.19`, `Lakona.Tool 0.43.133`, and `Lakona.Hub 0.18.13`.

- Game servers separate client-facing and cluster RPC logs under
  `Lakona.Game.Rpc` and `Lakona.Game.Cluster.Rpc`; migrate existing low-level
  request category overrides to these application categories.
- Independent payload switches enable bounded, member-redacted typed request
  and response snapshots. Payload output remains disabled by default even at Trace.

## 2026-11-13 — Long-run statistics, notification isolation and Game heartbeat policy

**Key releases:** `Lakona.Game.LoadTesting 0.2.0`, `Lakona.Game.Server 0.54.11`,
`Lakona.Game.Client 0.6.0`, `Lakona.Tool 0.43.132`, and `Lakona.Hub 0.18.12`.

- Operation and error counts now use 64-bit integers from recording through
  reporting, preventing negative counts and summary overflow beyond the 32-bit
  limit. The public summary records have breaking signature changes: recompile
  consumers and use `long` for operation counts. User counts and latency
  distribution semantics remain unchanged.
- Remote notification batches are isolated by exact gateway and session, so a
  slow recipient cannot hold unrelated sessions' delivery or response publication.
  FIFO and resource budgets are preserved; cross-session fan-out uses more RPC
  calls in exchange for isolation, without changing the wire protocol.

- Game client heartbeat policy comes exclusively from the server handshake.
  `LakonaGameClientOptions` no longer inherits `RpcClientOptions` or exposes
  KeepAlive. Remove client KeepAlive initializers and configure
  `Lakona:Heartbeat` on the server; standalone RPC options are unchanged.
  This is an intentional source and binary breaking change: rebuild clients.

## 2026-11-12 — RPC reliability, Actor hotfix consistency and Hub setup

**Key releases:** `Lakona.Rpc.Client 0.14.18`, `Lakona.Game.Client 0.5.28`,
`Lakona.Rpc.Transport.WebSocket 0.11.47`, `Lakona.Game.Server 0.54.10`,
`Lakona.Tool 0.43.125`, and `Lakona.Hub 0.18.1`.

- RPC client shutdown retains cancellation callback failures while joining
  startup and active I/O and releasing owned resources. Concurrent and repeated
  disposal share the final result, including any cleanup failures. WebSocket
  receives accept maximum-sized legal frames followed by another frame in the
  same message while retaining the existing frame and buffer limits.
  Background client-notification failures use bounded, sanitized warnings at
  both send and routing boundaries, while each send failure is counted once.
- Queued remote Actor posts select the current Hotfix generation when execution
  begins, matching local posts and calls. Waiting posts no longer lease an old
  generation; an executing turn retains its generation until completion. Hotfix
  activation rejects malformed CLI arguments before sending a request, so a
  missing option value cannot silently remove the expected-version check.
  Generated Actor code declares its nullable context, eliminating CS8669
  without requiring consumer warning suppression.
- Hub's private SDK setup selects supported archives instead of system installers,
  and rejects missing archive choices before downloading. Hash verification,
  version validation and atomic activation remain in place. Settings saves are
  serialized so an older background write cannot overwrite the latest explicit
  save; shutdown waits for active disk writes without waiting on UI continuations.
  BuildTag edits and packaging use the inspected server directory, so renamed
  server roots remain usable throughout the workflow.
  Windows switches to an offline per-user EXE installer with a branded update
  window, signed payload verification and startup-failure rollback. Existing MSI
  users migrate once through setup; new releases no longer build or publish MSI.
  Windows publisher signing remains deferred.

## 2026-11-11 — Actor dispatch consistency and bounded lifecycle cleanup

**Key releases:** `Lakona.Game.Server 0.54.6`, `Lakona.Game.Clustering.Redis 0.1.123`,
`Lakona.Tool 0.43.118`, and `Lakona.Hub 0.17.132`.

- Generated Actor method IDs now match runtime lookup for array requests and
  results, multidimensional arrays, and nested generic types. Rebuild Hotfix
  with the updated bundled compiler; the runtime identity and hash rules remain
  unchanged.
- Actor timer callbacks now follow the owning Actor's node role during initial
  load and reload, preventing unrelated nodes from activating remote Behaviors
  and failing on their role-specific component dependencies.
- Session termination closes the captured connection before awaiting lifecycle
  cleanup. Actor Directory coalesces pending Membership views, rejects superseded
  transfer results and joins transition workers at shutdown, bounding retained
  work while preserving exact activation ownership and fail-closed recovery.
  Shutdown also retains admission for accepted Actor work until execution ends,
  including posts and calls whose callers have canceled or timed out.
  Membership rejects excess joins before writing member records, preserving
  existing nodes' refresh and normal incarnation replacement at capacity.
  Redis Membership retains canceled connection attempts and closes their late
  results before disposal completes.

## 2026-11-10 — Hotfix cleanup, runnable Compose and load-run lifecycle

**Key releases:** `Lakona.Game.Server 0.54.0`, `Lakona.Game.LoadTesting 0.1.4`,
`Lakona.Tool 0.43.109`, and `Lakona.Hub 0.17.123`.

- Removed the unused candidate rollback interfaces and their legacy Actor
  machinery. Consumers referencing those interfaces must migrate to
  `IHotfixRuntimePublicationParticipant` and rebuild; this is a source and
  binary breaking change. Current publication transactions and Startup Actor
  rollback retain their existing behavior.
- Generated local Compose images include App and Hotfix dependencies, publish
  the selected TCP or UDP business port, and accept container-external clients
  while keeping management private. The unified E2E entry can verify real login
  and push against these images with local or published packages.
- Load runs wait for every started user and its cleanup before completing.
  External cancellation now consistently throws cancellation after draining,
  including after ramp-up; callers relying on a partial summary must handle
  cancellation. Normal duration expiry still returns the final summary.

## 2026-11-09 — Reliable Membership recovery and Actor/Hotfix execution

**Key releases:** `Lakona.Game.Server 0.53.32`, `Lakona.Game.Clustering.Postgres 0.1.102`,
`Lakona.Game.Clustering.MySql 0.1.102`, and `Lakona.Game.Clustering.Redis 0.1.102`.

- Table refresh and heartbeats progress independently of peer probes and startup
  gossip, retaining the table-loss safety deadline and table maintenance during
  Actor shutdown; Membership owns and joins both loops.
- All Membership providers preserve current heartbeats during structural updates
  and reject stale death proposals. Join retries retain their original generation,
  preventing older startups from displacing newer same-named processes.
- Repeated Hotfix activation preserves the previous distinct version for rollback
  while retaining recovery when the version pointer and running generation
  disagree. Actor posts preserve tracing without inheriting wait dependencies;
  rebuilt local Route posts complete on acceptance, matching remote routes.
  Callers that require execution completion must use `CallAsync`.

## 2026-11-07 — Large RPC messages with bounded delivery queues

**Key releases:** `Lakona.Rpc.Core 0.16.5`, `Lakona.Rpc.Client 0.14.15`, `Lakona.Rpc.Transport.Kcp 0.11.61`,
and `Lakona.Game.Server 0.53.26`.

- KCP message mode carries large RPC frames through checked, bounded chunk writes;
  client ACK processing continues independently of application receives. Validated
  per-endpoint tuning and buffer ownership transfer reduce large-message overhead.
- Large cross-node notifications use singleton batches. RPC sending, encoded
  notification queues and reliable Outboxes enforce retained-data budgets, with
  explicit overload outcomes and cancellation/shutdown cleanup.
- Client dispatch uses an atomic idle handoff to prevent lost wake-ups under
  concurrent RPC traffic; repeated KCP signals coalesce without exceptions.

## 2026-11-06 — Recoverable first binding for deferred game sessions

**Key releases:** `Lakona.Game.Server 0.53.25`.

- A session created before its connection is known can establish and resume on
  either delivery policy. If the client fails to acknowledge first binding, the
  server revokes that attempt's ticket and preserves the session for retry.
- Custom registries can implement `IGameSessionEndpointBindingRegistry` to
  reserve the first binding and commit the endpoint policy with it.

## 2026-11-05 — Ordered reliable delivery and RPC listener supervision

**Key releases:** `Lakona.Game.Server 0.53.22` and `Lakona.Rpc.Server 0.17.23`.

- The server sends retained reliable notifications in sequence on the replacement
  connection before opening business request admission and live delivery.
- Custom session registries that support reliable recovery must implement
  `IGameSessionRegistry.TryMarkReliableReplayReadyAsync` to verify the current
  connection and release its replay hold atomically.
- A terminal RPC listener failure marks the node NotReady and starts host
  shutdown. The standard Game server runner propagates the failure after cleanup.

## 2026-11-04 — Endpoint-encoded notifications and Hotfix calls across reloads

**Key releases:** `Lakona.Game.Server 0.53.18`, `Lakona.Rpc.Core 0.16.2`,
`Lakona.Rpc.Server 0.17.21`, `Lakona.Tool 0.43.69`, and `Lakona.Hub 0.17.81`.

- Business notifications use the session's registered endpoint serializer,
  including application converters. Local delivery, gateway relay and reliable
  replay carry the same encoded payload. Rebuild generated server callback
  proxies with the matching RPC packages.
- `lakona.cluster.v7` carries the serializer profile across nodes. Stop the
  old cluster and deploy the complete node group with a new BuildTag and
  Membership store. Register matching profiles on all notification publishers.
- A Hotfix call that spans a reload can complete nested framework operations
  using its original generation, including mapping an RPC exception to its
  declared business reply with a handler registered exclusively in Hotfix. The original
  exception and request ID remain available in server logs.

## 2026-10-29 — Actor timers without business arguments

**Key releases:** `Lakona.Game.Server 0.53.15`, `Lakona.Game.Testing 0.3.55`,
`Lakona.Tool 0.43.65`, and `Lakona.Hub 0.17.76`.

- Actor timers support argument-free creation and `TimerTick` callbacks alongside
  existing generic APIs, preserving activation ownership and Hotfix dispatch.
- Unity samples and generated game projects no longer require unused timer DTOs.

## 2026-10-26 — Refined Lakona Hub visual identity

**Key releases:** `Lakona.Hub 0.17.73`.

- Hub introduces a distinctive geometric black-panther mark across Windows, macOS,
  and Linux, with black fur, gold edging, rounded jaguar ears, a broad jaw, and
  a coordinated sidebar brand treatment that remains legible at small icon sizes.
- Neutral surfaces, restrained accent use, consistent icon sizing, and refined
  spacing improve the desktop experience without changing project workflows.
- Project pages and creation forms now keep environment status and explanatory
  copy out of the default view, using contextual guidance while preserving errors
  and actionable validation.

## 2026-10-23 — Actor initialization snapshots and Ensure readiness

**Key releases:** `Lakona.Game.Server 0.53.14`, `Lakona.Game.Testing 0.3.54`,
`Lakona.Tool 0.43.64`, and `Lakona.Hub 0.17.68`.

- Actor placement can carry a stable serialized initialization snapshot into
  `ActorStartCall<TArgs>`, while preserving parameterless startup. Existing
  activations ignore new input; Ensures joining the same in-flight activation
  await its success or failure, including across nodes. A delayed request may
  begin a new activation after an earlier attempt fails and is cleaned up.
- Failed startup retains normal activation compensation. Local and multi-host
  tests cover snapshot isolation, concurrent waiters, cancelled followers,
  contract mismatch, rollback and subsequent activation without replaying input.
- Startup argument contracts now have compile-time diagnostics and specific runtime
  repair hints. Public `LakonaGameServer.BuildAsync` supports full application host
  tests; nested DTO and custom formatter examples cover actual activation and calls.

## 2026-10-22 — Graceful Actor shutdown after Membership withdrawal

**Key releases:** `Lakona.Game.Server 0.53.11`, `Lakona.Game.Testing 0.3.51`,
`Lakona.Tool 0.43.61`, and `Lakona.Hub 0.17.64`.

- Startup and ordinary Actors retire from their exact local activation proof
  after the node leaves routing. The last node can complete claim release after
  a confirmed Stopping commit, without admitting new work or hiding Directory
  outages. Delayed retirement preserves replacement activations.
- Real Host regression tests cover single-node and two-node shutdown, timer
  cancellation, ActorStop before component cleanup, and repeated stop.

## 2026-10-19 — Automatic RPC generation and reliable keepalive

**Key releases:** `Lakona.Rpc.Core 0.16.1`, `Lakona.Game.Client 0.5.18`,
`Lakona.Tool 0.43.60`, and `Lakona.Hub 0.17.63`.

- Referencing `Lakona.Game.Client` now enables the generated Game client and
  typed RPC API across Unity, Tuanjie, Godot, and .NET clients without opt-in
  properties. RPC client and server generation follows runtime references and
  project roles: App owns stable server bindings and Hotfix suppresses them.
- Breaking configuration/API change: remove `LakonaRpcGenerateClient`,
  `LakonaGameGenerateClient`, `LakonaRpcGenerateServer`, and client assembly
  attributes from existing projects, then rebuild with matching runtime packages. Configure custom
  client namespaces through `LakonaRpcGeneratedNamespace`.
- Keepalive no longer restores a pending probe after an early Pong has already
  cleared it, preventing false peer timeouts on responsive connections. Tests
  explicitly control this ordering and bound requests and cleanup.

## 2026-10-16 — Explicit component dependency and State boundaries

**Key releases:** `Lakona.Game.Server 0.53.6`, `Lakona.Tool 0.43.57`,
and `Lakona.Hub 0.17.59`.

- Component constructors now require concrete marked ComponentState for custom
  App dependencies, including method-only use. State keeps data and actual
  disposal implementations; business methods and computed properties belong
  in Hotfix. Framework services, generated ActorAccess and third-party clients
  retain their existing injection paths.
- Breaking authoring change: migrate custom App resource APIs into Hotfix
  components, remove manual State registration and route consumers through the
  unique owner. Rebuild App/Hotfix together and restart; compiler/runtime checks,
  generated guidance and the public Skill Pack enforce the same declarations.

## 2026-10-15 — Actor activation identity for business behavior

**Key releases:** `Lakona.Game.Server 0.53.3`, `Lakona.Tool 0.43.53`,
and `Lakona.Hub 0.17.55`.

- `ActorContext.ActivationId` exposes the hosted instance's identity from
  `[ActorStart]` onward for local and distributed Actors. It survives Hotfix
  reloads and changes when the same Actor id is destroyed and recreated.

## 2026-10-14 — Hotfix components with stable resource state

**Key releases:** `Lakona.Game.Server 0.53.0`, `Lakona.Tool 0.43.49`,
and `Lakona.Hub 0.17.51`.

- HotfixComponent unifies node-level tools and resource lifecycles. Optional App
  ComponentState survives reload; constructor dependencies order first Start and
  reverse final Stop, with the latest generation performing shutdown.
- Breaking change: remove ILakonaModule without an adapter. Move stable resource
  registration to HotfixComponent's ComponentConfigureServices and business lifecycle logic to ComponentStart/ComponentStop;
  inject concrete components, rebuild App/Hotfix together and restart. Components
  do not support detached work; scheduled work stays in Actor + Behavior.
- Agar persistence, runtime/test hosting and generated project guidance use the
  same State ownership, role selection and lifecycle rules.

## 2026-10-10 — Membership failure evidence and safety deadlines

**Key releases:** `Lakona.Game.Server 0.52.1`, `Lakona.Tool 0.43.46`,
and `Lakona.Hub 0.17.48`.

- Membership distinguishes failed target probes from unknown intermediary
  outcomes. Unknown rounds do not advance suspicion or refresh votes; nested
  probe budgets leave time for a helper's reply, and startup cleanup requires
  failed direct contact with an expired peer.
- Cluster protocol `lakona.cluster.v6` carries these results and budgets.
  Upgrade the whole cluster while stopped, using a new BuildTag and Membership
  store; old and new protocol generations cannot run together.
- An independent monotonic table-contact deadline fences admission and cancels
  membership work even when a dependency hangs. Late success cannot revive an
  expired node; already-admitted work retains the normal drain contract.

## 2026-10-08 — Connection notifications and integration guidance

**Key releases:** `Lakona.Game.Server 0.51.5`, `Lakona.Game.Client 0.5.15`,
`Lakona.Rpc.Client 0.14.8`, `Lakona.Rpc.Core 0.14.11`, `Lakona.Tool 0.43.43`,
and `Lakona.Hub 0.17.45`.

- Generated projects bundle `lakona-integrate-game-client` to guide connection
  progress, business login, automatic recovery, main-thread presentation, and
  disposal using the generated client's connection lifecycle API.
- Package README files provide installation and minimal entry examples, with
  detailed configuration, lifecycle, and tutorials linked to the maintained
  documentation and public Skills.
- RPC and generated Game clients publish ordered `ConnectionStateChanged`
  notifications, including recovery progress before the stopped generation
  finishes draining. Subscriber failures are isolated, and engine UI guidance
  covers main-thread delivery and stale client ownership. Cluster clients evict
  stopped connections before response draining finishes, share replacement
  connections on demand, and retain draining clients for shutdown cleanup.

## 2026-10-05 — Client connection lifecycle queries

**Key releases:** `Lakona.Rpc.Client 0.14.6`, `Lakona.Rpc.Core 0.14.9`,
`Lakona.Game.Client 0.5.13`, `Lakona.Tool 0.43.40`, and `Lakona.Hub 0.17.42`.

- RPC clients expose a synchronized five-state connection lifecycle. Generated
  Game clients expose six connection states and a derived `IsConnected`, tracking
  the current connection across handshake, recovery, and disposal independently
  of business login and session phase.
- Locally stopped connections become visible before queued work finishes
  draining, while existing disconnect-event, delivery, and cleanup ordering remain
  unchanged. Upgrade the matching runtime and generator packages and rebuild
  generated clients; applications no longer need to retain a transport to query
  connection availability.

## 2026-09-30 — Reliable notification failure diagnostics

**Key releases:** `Lakona.Game.Server 0.51.1`, `Lakona.Game.Testing 0.3.32`,
`Lakona.Tool 0.43.39`, and `Lakona.Hub 0.17.41`.

- Reliable notification diagnostics distinguish send exceptions from pending
  capacity loss through separate counters and safe session-correlated warnings.
  Capacity warnings include the pending count and sequence/ACK snapshot; send
  warnings are rate limited and omit payloads and exception text. Reliable
  delivery, ACK, and recovery semantics are preserved.
- Generated projects adopt the updated server package through the Tool and Hub
  release dependency closure.

## 2026-09-24 — Host startup and configuration reliability

**Key releases:** `Lakona.Game.Server 0.51.0`, `Lakona.Game.Testing 0.3.31`,
`Lakona.Tool 0.43.38`, and `Lakona.Hub 0.17.39`.

- Readiness waits for the complete Host startup, including HTTP listeners.
  Startup failures stop started modules. Startup and shutdown failures retain
  the original exception even when final resource disposal also fails. Failed
  node startup shares one cooperative rollback deadline across stages and modules.
  Management HTTP uses ASP.NET Core routing; 0.51.0 removes the unused public
  health and local-admin routers. Use the standard host for HTTP dispatch
  ([migration](docs/http.md#aspnet-core-host)).
- Invalid boolean, integer, and seconds settings fail with their configuration
  path. JSON role arrays replace indexed values consistently with service arrays.
  Guardrails now validate effective options directly; custom validation rules and
  resolved DTO APIs are removed in 0.50.0. Move application checks into modules;
  see [the migration guide](docs/guardrails.md#upgrade-to-gameserver-0500).
- Timer arguments reject polymorphic values with a precise path instead of
  dropping derived properties. Declare the actual concrete DTO type or copy
  values into the declared DTO; existing non-polymorphic payloads remain compatible.

## 2026-09-22 — Unified RPC dispatch and client lifecycle ownership

**Key releases:** `Lakona.Rpc.Core 0.14.2`, `Lakona.Rpc.Server 0.17.4`,
`Lakona.Rpc.Client 0.14.0`, `Lakona.Game.Client 0.5.7`, and `Lakona.Tool 0.43.16`.

- RPC Host cleanup now covers acceptor failures and canceled admission, and all
  server handlers share the registry dispatch path used by production and tests.
- Moved Game client connection, recovery, and disposal out of generated source
  into the client runtime. Generated typed APIs remain compatible; upgrade the
  matching packages and rebuild clients. Disposal also cancels and joins an
  initial connection still in progress.
- Removed `RpcClientRuntime.SetNotificationDispatchMiddleware` and
  `RpcNotificationDispatchMiddleware` in Rpc.Client 0.14.0. Custom callers must
  remove the hook and rebuild; any needed handler wrapping belongs in their
  notification implementation. Generated clients and Game receive admission
  remain unchanged.

## 2026-09-21 — Explicit Actor cancellation and unified diagnostics

**Key releases:** `Lakona.Game.Server 0.49.2`, `Lakona.Game.Testing 0.3.2`,
`Lakona.Rpc.Core 0.14.1`, `Lakona.Tool 0.43.3`, and `Lakona.Hub 0.17.3`.

- Removed remote Actor cancellation propagation. Caller cancellation and timeout
  end the wait; accepted work continues. Business cancellation uses explicit
  domain commands.
- Behavior entry methods now take only the Actor and request DTO. Remove their
  `CancellationToken` parameter and rebuild Hotfix assemblies and generated
  callers. Lifecycle and timer cancellation remain available. Cluster protocol `lakona.cluster.v5` removes cancellation messages and
  invocation ids. Upgrade cluster nodes together; older protocols are rejected.
- Unified diagnostic IDs as `LAKONA` plus five digits across runtime, Hotfix,
  RPC, and project generation. Update suppressions and health-code filters using
  the [diagnostic migration table](docs/guardrails.md#migration-from-previous-ids).

## 2026-09-18 — Hub theme selection

**Key releases:** `Lakona.Hub 0.16.5`.

- Added a complete light appearance and a persisted Settings choice for dark,
  light, or the operating-system theme. Theme changes apply immediately through
  Avalonia's shared theme variants on Windows, macOS, and Linux.

## 2026-09-17 — Per-session Hotfix lifecycle selection

**Key releases:** `Lakona.Game.Server 0.48.1`, `Lakona.Tool 0.42.1`, and
`Lakona.Hub 0.16.4`.

- Sessions select their lifecycle handler at creation. Live selections survive
  Hotfix replacement and prevent removal of handlers still in use.
- Samples and generated projects bind handlers explicitly. Agar separates
  control and realtime notifications, with state commands returning no snapshot.
- Windowed Hub surfaces draw their activation-aware edge as a separate overlay,
  preserving the highlighted line through every rounded corner. The borderless
  application surface uses a brief cross-platform CRT-style
  squash-and-collapse transition before closing, while minimizing remains
  immediate. The borderless Windows frame also avoids the rectangular glass
  margin produced by native border metadata.

## 2026-09-16 — Typed Hotfix lifecycle contracts and earlier validation

**Key releases:** `Lakona.Game.Server 0.47.0`, `Lakona.Tool 0.41.0`, and
`Lakona.Hub 0.15.0`.

- Startup declaration and Timer DTO errors are caught during compilation and
  checked again before publication. Invalid Startup roots are rejected before
  configuration executes. Lifecycle classes now use `[HotfixLifecycle]` with
  direct interface calls without RPC method IDs and documented callback semantics, enabling
  IDE navigation and compiler signature checking in samples and new projects.
  Session hooks include recovery after replay; lifecycle calls carry only event
  data, with dependencies supplied through constructor injection.
- Component cycles receive compiler diagnostics and runtime activation guards.
  Lazy components receive registration-metadata prechecks for missing and scoped
  dependencies, with explicit coverage warnings for opaque resolution paths.
- Admin and CLI responses preserve repair guidance, log correlation, and the
  distinction between candidate and loaded versions. Candidate cleanup errors
  no longer hide the original failure or silently pass validation; retirement
  errors preserve the published generation.

## 2026-09-15 — Single-path Actor lifecycle and minimal timer data

**Key releases:** `Lakona.Game.Server 0.45.0`, `Lakona.Tool 0.39.5`,
`Lakona.Hub 0.13.5`, `Lakona.Game.Testing 0.2.18`,
`Lakona.Game.Clustering.Postgres 0.1.17`, `Lakona.Game.Clustering.MySql 0.1.17`,
and `Lakona.Game.Clustering.Redis 0.1.17`.

- Stable Actor classes are state-only and no longer expose activation or
  deactivation overrides. `[ActorStart]` and `[ActorStop]` are the sole
  user-authored Actor lifecycle entry points.
- `TimerTick<TArgs>` now contains only `TimerId` and `Args`. Behaviors obtain
  their own business time and injected dependencies.
- Canceling a timer prevents pending and future callbacks. A callback which
  has started runs to completion; shutdown continues to wait for it.

## 2026-09-14 — Activation-owned timers and lossless admission

**Key releases:** `Lakona.Game.Server 0.44.0`, `Lakona.Tool 0.39.0`,
`Lakona.Hub 0.13.0`, `Lakona.Game.Testing 0.2.13`,
`Lakona.Game.Clustering.Postgres 0.1.12`, `Lakona.Game.Clustering.MySql 0.1.12`,
and `Lakona.Game.Clustering.Redis 0.1.12`.

- Timer APIs and implementation share `Lakona.Game.Server.Hotfix.Timers`, with
  synchronous creation and cancellation. Actor timers select `[ActorTimer]`
  Behavior methods directly, execute in the
  exact activation's mailbox, and cancel automatically when it stops. Queued
  callbacks acquire the current Hotfix generation only when execution begins.
- Timer capacity pressure delays accepted work without dropping it. Periodic
  timers schedule from actual start after actual completion, with no historical
  tick backlog. They replace the independent `LakonaTimer` creation API and
  `[HotfixTimer]` callbacks; Agar and MMO samples use Behavior callbacks.
- Generated game projects use activation-owned simulation timers, removing the
  timer-to-Actor forwarding call while preserving navigation to Behavior code.

## 2026-09-10 — Packaging compatibility and shared dependency identity

**Key releases:** `Lakona.Game.Server 0.43.1`, `Lakona.Hub 0.12.24`,
`Lakona.Tool 0.38.24`, `Lakona.Game.Testing 0.2.12`, and
`Lakona.Game.Clustering.Redis 0.1.11`, `Lakona.Game.Clustering.MySql 0.1.11`,
and `Lakona.Game.Clustering.Postgres 0.1.11`.

- Hub's packaging dialog saves valid BuildTag edits immediately to the shared
  project properties, with validation and save failures blocking packaging.
- Hotfix shares host-owned runtime dependencies even when its package contains
  copies, preserving third-party constructor-injection type identity while
  keeping Hotfix-only libraries reloadable. Full and standalone Hotfix packaging
  omit byte-identical host runtime assets, including native assets and resources,
  while preserving private dependencies and ordinary publish content.

## 2026-09-09 — Complete Hotfix deployment dependencies

**Key releases:** `Lakona.Tool 0.38.21` and `Lakona.Hub 0.12.20`.

- Full and Hotfix packages carry Hotfix runtime dependencies and nested publish
  assets with checksums, allowing libraries referenced only by Hotfix to run
  after deployment without duplicate App references.

## 2026-09-08 — Ordered RPC entry and reliable receipt acknowledgements

**Key releases:** `Lakona.Rpc.Core 0.14.0`, `Lakona.Rpc.Client 0.13.0`,
`Lakona.Rpc.Server 0.17.0`, `Lakona.Game.Client 0.5.0`, and
`Lakona.Game.Server 0.43.0`.

- Client pushes and RPC continuations enter in received order; incomplete awaits
  permit interleaving. Server request entry and connection writing use FIFO
  queues, with Game notification delivery coordinated before related responses.
- ReliablePush acknowledges receipt into the client queue rather than business
  completion. Failed business processing no longer controls replay; cumulative
  cursors represent received sequences.
- Generated clients preserve their dispatch context across reconnects and finish
  the replay heartbeat before announcing recovery.

## 2026-09-04 — Reliable Actor placement and activation-aware Hub windows

**Key releases:** `Lakona.Game.Server 0.42.9`,
`Lakona.Game.Testing 0.2.10`, `Lakona.Game.Clustering.Postgres 0.1.9`,
`Lakona.Game.Clustering.Redis 0.1.9`,
`Lakona.Game.Clustering.MySql 0.1.9`, `Lakona.Tool 0.38.14`, and
`Lakona.Hub 0.12.13`.

- Concurrent `EnsureAsync` requests for the same absent Actor now converge on
  one local activation without a spurious placement failure, preserving the
  idempotent placement contract across local and remote hosts.
- Windowed Hub surfaces now use an activation-aware theme-yellow edge and a
  soft exterior shadow, while maximized windows remain flush and undecorated.

## 2026-09-03 — Framework-owned session termination delivery

**Key releases:** `Lakona.Game.Server 0.42.8`,
`Lakona.Game.Testing 0.2.9`, `Lakona.Game.Clustering.Postgres 0.1.8`,
`Lakona.Game.Clustering.Redis 0.1.8`,
`Lakona.Game.Clustering.MySql 0.1.8`, `Lakona.Tool 0.38.13`, and
`Lakona.Hub 0.12.11`.

- Server-initiated termination now sends its fixed framework notification
  directly through the bound RPC connection before disconnecting it, independent
  of application callback binders. Its atomic terminal transition also closes
  the exact connection that wins a concurrent recovery/rebind race.

## 2026-09-02 — Stable Startup Actor affinity across Hotfix reloads

**Key releases:** `Lakona.Game.Server 0.42.5`,
`Lakona.Game.Testing 0.2.6`, `Lakona.Game.Clustering.Postgres 0.1.5`,
`Lakona.Game.Clustering.Redis 0.1.5`,
`Lakona.Game.Clustering.MySql 0.1.5`, `Lakona.Tool 0.38.10`, and
`Lakona.Hub 0.12.8`.

- Startup Actor business-key affinity is now independent of Hotfix generation,
  so rolling mixed-version publication cannot fork strongly stateful ownership.
- Actor and Hotfix documentation now define Startup Actor placement, ownership,
  fencing, failure, and behavior-reload invariants explicitly.

## 2026-08-31 — Fail-loud Membership upgrades

**Key releases:** `Lakona.Game.Server 0.42.4`,
`Lakona.Game.Clustering.Postgres 0.1.4`,
`Lakona.Game.Clustering.Redis 0.1.4`,
`Lakona.Game.Clustering.MySql 0.1.4`, `Lakona.Tool 0.38.6`, and
`Lakona.Hub 0.12.6`.

- Removed peer-formation settings now stop startup instead of silently falling
  back to one process-local Membership Table per server.
- Incompatible Redis Membership schema markers use the shared permanent-schema
  failure contract, so startup reports deployment instructions without retrying.

## 2026-08-28 — Actor resilience, Hub progress, and current Agent Skills

**Key releases:** `Lakona.Game.Server 0.42.3`, `Lakona.Game.Testing 0.2.5`,
`Lakona.Game.Clustering.Postgres 0.1.3`,
`Lakona.Game.Clustering.Redis 0.1.3`,
`Lakona.Game.Clustering.MySql 0.1.3`, `Lakona.Tool 0.38.5`, and
`Lakona.Hub 0.12.5`.

- Actor Directory transition locks, recovery telemetry, bounded receiver-side
  Membership catch-up, deterministic Membership-view barriers, and five-node
  TestCluster stress coverage now exercise cancellation, failed handoffs,
  incarnation fencing, snapshots, churn, and partitioned joins without leaking
  transient view propagation as call failure.
- Hub project creation reports bounded stage-by-stage progress and preserves
  added times so newly created or imported projects sort truthfully.
- Bundled Agent Skills now follow role-based node ownership, state the
  process-memory lifetime of Actors and Timers, and cover current Agar recovery
  and generated Membership-provider paths.

## 2026-08-27 — Deployment-owned, pluggable Membership storage

**Key releases:** `Lakona.Game.Server 0.42.0`,
`Lakona.Game.Clustering.Postgres 0.1.0`,
`Lakona.Game.Clustering.Redis 0.1.0`,
`Lakona.Game.Clustering.MySql 0.1.0`, `Lakona.Game.Testing 0.2.0`,
`Lakona.Tool 0.38.1`, and `Lakona.Hub 0.12.1`.

- `Lakona.Game.Server` now owns a storage-neutral Membership Table interface,
  while PostgreSQL, MySQL, and Redis implementations ship as independent
  Adapter packages without leaking infrastructure clients into the runtime.
- PostgreSQL Membership uses one transactional, repeatable deployment-owned
  schema; runtime credentials no longer need DDL privileges, and incompatible
  schemas fail startup with actionable deployment instructions.
- Tool, Hub, and Agar select Memory, PostgreSQL, Redis, or MySQL explicitly,
  generate the required package and configuration, and keep provider-specific
  resources off nodes that do not use them.

## 2026-08-26 — Full-stack TestCluster and bounded Actor calls

**Key releases:** `Lakona.Game.Testing 0.1.6`,
`Lakona.Game.Server 0.41.12`, `Lakona.Tool 0.37.12`, and
`Lakona.Hub 0.11.12`.

- Cluster Actor calls now use receiver-local TTL countdowns and correlated
  cancellation, never retry ambiguous outcomes, finish pending callers during
  shutdown, and surface closed connections as typed `NodeUnavailable` results.
- The new in-process TestCluster loads generated Hotfix assemblies and tests
  real Membership, role-aware placement, Directory routing, mailbox dispatch,
  exact activation, directed partitions, node churn, and parallel isolation.
- Teardown drains Actor hosts while Directory peers remain available, preserves
  rollback failures, reports actionable convergence diagnostics, and
  distinguishes convergence timeout from caller cancellation deterministically.

## 2026-08-25 — Role-based Actor lifecycle and recovery

**Key releases:** `Lakona.Game.Server 0.41.8`, `Lakona.Tool 0.37.8`, and
`Lakona.Hub 0.11.8`.

- `[NodeRole]` declarations now govern Actor, application Module, Hotfix HTTP,
  and generated-project placement through one ordered node lifecycle with
  readiness, reverse rollback, graceful drain, and role-local dependencies.
- `ActorActivationCatalog` is the sole process-local activation authority;
  exact identities fence delayed work, immutable recovery snapshots fail
  closed, and Membership-aware cached routes retry only proven stale outcomes.
- Membership maintenance is deterministic and testable, while seeded 3–10 node
  scenarios and Agar's three-node E2E cover join, restart, shutdown, continuous
  traffic, and whole-cluster recovery.

## 2026-08-24 — Membership-backed, strongly consistent Actor Directory

**Key releases:** `Lakona.Game.Server 0.40.44`, `Lakona.Tool 0.36.49`, and
`Lakona.Hub 0.10.51`.

- An Orleans-style shared Membership Table replaces leader election, replicated
  logs, voter promotion, and static peers with exact-incarnation CAS admission,
  bounded probes, suspicion, gossip, outage fencing, and crash recovery.
- A virtual-partition Actor Directory driven by committed Membership views
  replaces replicated Actor Location shards, adding locked handoff, snapshot
  validation, skipped-view recovery, exact activation fencing, and fail-closed
  conflict handling without persistent Actor locations.
- `NodeReference + ActorActivationId` is the only ownership contract, one
  infrastructure-isolated environment replaces logical cluster/service ids,
  and generated Agar/Godot paths validate the new singleton schema.

## 2026-08-21 — Resilient and observable RPC Sessions

**Key releases:** `Lakona.Rpc.Core 0.13.16`,
`Lakona.Rpc.Client 0.12.25`, `Lakona.Rpc.Server 0.16.13`,
`Lakona.Rpc.Serializer.Json 0.11.17`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.18`,
`Lakona.Rpc.Transport.Kcp 0.11.38`,
`Lakona.Rpc.Transport.Loopback 0.11.17`,
`Lakona.Rpc.Transport.Tcp 0.11.22`,
`Lakona.Rpc.Transport.WebSocket 0.11.24`,
`Lakona.Game.Client 0.4.21`, `Lakona.Game.Server 0.40.36`,
`Lakona.Tool 0.36.41`, and `Lakona.Hub 0.10.42`.

- Unexpected request-gate and handler failures share the sanitized
  `InternalError` outcome with structured root-cause logs, while listener faults
  survive bounded acceptance and cleanup without disabling the Session.
- Session completion owns keepalive cancellation, transport release, and exactly
  one terminal request outcome with queue-duration telemetry; client observers
  are isolated and late responses return pooled payloads immediately.
- KCP establishment now has a finite retransmitting deadline, explicit capacity
  rejection, and endpoint-plus-conversation identity so lost bootstrap packets
  and rapid endpoint reuse cannot hang or misroute Sessions.

## 2026-08-20 — Safe RPC frame ownership and KCP intake

**Key releases:** `Lakona.Rpc.Core 0.13.15` and
`Lakona.Rpc.Transport.Kcp 0.11.35`.

- Removed the unused transport-handshake admission callback so arbitrary
  application work can no longer freeze the shared UDP receive loop and delay
  established connections.
- Kept KCP responsible for bounded transport establishment while making the
  RPC Host Session admission seam the sole owner of application and framework
  connection policy.
- Every non-empty `TransportFrame` is now an independent, idempotently
  disposable buffer lease so duplicate or concurrent disposal cannot invalidate
  another live slice, with defined disposed-handle, shared-empty-frame, and
  atomic slice-acquisition behavior.

## 2026-08-19 — Bounded RPC hosting, envelopes, and packaging diagnostics

**Key releases:** `Lakona.Rpc.Core 0.13.14`, `Lakona.Rpc.Server 0.16.7`,
`Lakona.Rpc.Serializer.Json 0.11.14`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.15`,
`Lakona.Rpc.Transport.Kcp 0.11.33`, `Lakona.Rpc.Transport.Tcp 0.11.20`,
`Lakona.Rpc.Transport.WebSocket 0.11.22`, `Lakona.Tool 0.36.23`, and
`Lakona.Hub 0.10.23`.

- Made RPC hosts token-driven so only application composition roots own Ctrl+C
  and service-lifetime signals, bounded overload responses and cooperative
  shutdown, and reports incomplete cleanup without racing Session-scoped state.
- The complete decoded RPC envelope now has one 64 MiB resource budget, with
  security-transformed frame and length-prefixed limits derived from it and
  verified at exact and one-byte-over boundaries.
- Hub packaging failures keep actions reachable, preserve bounded complete UTF-8
  logs, expose their folder, and decode redirected `dotnet` output correctly in
  both Hub and CLI workflows.

## 2026-08-17 — Cluster and RPC protocol ownership

**Key releases:** `Lakona.Rpc.Core 0.13.13`, `Lakona.Rpc.Client 0.12.19`,
`Lakona.Rpc.Server 0.16.1`, `Lakona.Rpc.Serializer.Json 0.11.13`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.14`, `Lakona.Rpc.Transport.Kcp 0.11.31`,
`Lakona.Rpc.Transport.Loopback 0.11.14`, `Lakona.Rpc.Transport.Tcp 0.11.18`,
`Lakona.Rpc.Transport.WebSocket 0.11.20`, `Lakona.Game.Client 0.4.15`,
`Lakona.Game.Server 0.40.20`, `Lakona.Tool 0.36.21`, and `Lakona.Hub 0.10.21`.

- Kept append, vote, proof, and snapshot-install ingress responsive while a
  Join, Promote, or Ready mutation waits on network replication; overlapping
  mutations remain fail-fast behind the node-owned change slot.
- Established `lakona.cluster.v1` as the early-development cluster protocol,
  compacted its active method assignments, and consolidated bounded Membership,
  KCP, and transport codecs under their owning modules; lifecycle protocol v4
  also binds Create/Ensure and Destroy to typed snapshot-owned dispatch.
- Updated the bundled public Skill Pack for session-owned client notifications,
  exact Actor placement destruction, and post-turn self-deactivation without
  exposing removed callback proxies or internal hosting seams.

## 2026-08-16 — Cluster Actor and composition invariants

**Key releases:** `Lakona.Game.Server 0.40.13`, `Lakona.Tool 0.36.13`, and
`Lakona.Hub 0.10.13`.

- Made Cluster Actor RPC handlers require the committed Membership owner at
  construction, eliminating the missing-membership path that bypassed cluster
  incarnation, Membership view, and exact activation proofs.
- Preserved distinct Actor Host and Startup Actor descriptor contracts while
  consolidating their validation, immutable metadata, publication bound,
  uniqueness, and ordering behind one internal authority.
- Required explicit Membership transport/state construction and made
  process-local versus clustered notification composition select exactly one
  framework-owned internal dispatcher without concrete-type probing.

## 2026-08-15 — Bounded cluster and Actor recovery

**Key releases:** `Lakona.Game.Server 0.40.10`, `Lakona.Tool 0.36.10`, and
`Lakona.Hub 0.10.10`.

- Closed Actor Location create/destroy recovery windows, retained exact
  activation evidence through failed release, and made shard stabilization
  deadline-bound and supersedable by the latest Membership view; made
  `ActorActivationId` the sole Actor-lifetime fence across directory,
  lifecycle RPC, and remote dispatch. Moved the distributed Actor Location
  implementation, Startup affinity authority, and lifecycle RPC adapter into
  the cluster-owned module while keeping only narrow ports and process-local
  activation evidence in the Actors module. Failed Create compensation now has
  an independent hard deadline and reports an unconfirmed outcome without
  discarding exact recovery evidence.
- Made committed `NodeReference` the sole route-owner fence, kept formation
  contacts endpoint-only, fenced lifecycle creation to the Hotfix generation
  that minted it, pruned departed replica bookkeeping, and made raw Cluster
  transport, protocol, binder, Membership-node, and handler machinery
  assembly-internal. This is a breaking cleanup of unsupported low-level APIs:
  applications must use the high-level server composition surface and rebuild
  against the public Membership observation contracts. Added deterministic
  recovery, pending-affinity, coordinator, allocation, diagnostics, and frozen
  SHA-256 layout coverage; removed per-selection reflection and boxing from
  canonical Actor identity creation. Consolidated bootstrap, restore,
  committed-view publication, and waiter ownership behind the single
  `IClusterMembership` state owner while limiting the hosted service to
  formation and process lifecycle. Committed snapshot restore cannot initialize
  that owner before formation validates and admits the local incarnation.
- Bounded Membership RPC and authority rounds with concurrent control fan-out
  and an enforced proof-renewal budget evaluated against the final registered
  Membership options; made failed Startup descriptor rollback install an
  explicitly non-cancelable process-lifetime local admission fence. This is a
  breaking `IClusterNodeDescriptorRefresher` change: callers must remove the
  cancellation-token argument from `MarkUnavailableAsync`. Removed the
  unreachable direct shard-handoff protocol so every Actor Location ownership
  change uses one survivor-registry recovery model. Readiness now follows the
  authority-backed distributed admission gate, and cluster Membership,
  authority, Actor Location recovery/failure classification, and notification
  backpressure emit bounded metrics and activities without identity tags.

## 2026-08-13 — Actor Location and notification authority redesign

**Key releases:** `Lakona.Game.Server 0.38.4`, `Lakona.Tool 0.35.4`, and
`Lakona.Hub 0.9.4`.

- Replaced the replicated activation protocol and generic cluster routing stack
  with a 1,024-shard, SHA-256 single-owner Actor Location DHT, typed lifecycle
  RPC, exact activation fencing, and explicit recovery barriers. Decoupled
  Membership from Actor and Startup affinity state; Startup keeps its
  public API while sticky keys use a typed affinity DHT and replica catalogs.
- Routed notifications directly from the opaque Session locator to the exact
  gateway, with bounded FIFO admission and owner-side quorum authority checks;
  Actor behavior now receives the decoded business key separately from the
  canonical `<actor-name>/<key>` runtime identity.
- Completed the explicit Actor lifecycle with cluster-wide, exact-activation
  `Place(id).DestroyAsync()` and post-turn `ActorContext.RequestDeactivation()`;
  Agar now rolls back failed room creation, creates fully running rooms in one
  behavior call, and retires successfully settled rooms. The stable framework
  now owns the reusable `ActorPlacement<TActor, TKey>` selector while generated
  Hotfix code retains only business-key-specific `Place` entry points. Timed-out
  retirement cancels queued lifecycle work before returning, preventing delayed
  deactivation after the timeout result is observed.

## 2026-08-12 — Process-local Actor boundary cleanup

**Key releases:** `Lakona.Game.Server 0.36.1`, `Lakona.Tool 0.33.4`, and
`Lakona.Hub 0.7.7`.

- Removed the public process-local `InMemoryActorDirectory`, the local
  placement middleman, and an unused generic Actor-directory protocol;
  clustered hosts now explicitly own Actor Location composition.

## 2026-08-11 — Application-owned observability

**Key releases:** `Lakona.Rpc.Server 0.16.0`, `Lakona.Game.Server 0.36.0`,
`Lakona.Rpc.Client 0.12.18`, `Lakona.Game.Client 0.4.14`,
`Lakona.Tool 0.33.3`, and `Lakona.Hub 0.7.6`.

- Made RPC and Game runtimes provider-agnostic: applications own logging
  providers, OpenTelemetry SDKs, exporters, sampling, and backends, while
  Lakona emits standard `ILogger`, `Meter`, and `ActivitySource` signals.
- Removed the private `Lakona:Observability` configuration,
  `/_lakona/diagnostics/*` protocol, in-process event buffer, exporter
  switches, and capability markers.
- Published a stable instrumentation-scope catalog, normalized custom metrics
  under `lakona.game.*`, added low-cardinality session population gauges, and
  instrumented RPC request count, response status, and dispatch duration;
  health remains an orchestration probe and Hotfix admin access moved to
  `Lakona:Management:Admin`.

## 2026-08-10 — Application-owned client logging and recoverable cluster startup

**Key releases:** `Lakona.Rpc.Client 0.12.17`, `Lakona.Game.Client 0.4.13`,
`Lakona.Game.Server 0.33.33`, `Lakona.Tool 0.32.35`, and `Lakona.Hub 0.6.38`.

- Moved the RPC client default from an embedded console provider to a null
  logger, so runtime consumers depend only on logging abstractions while
  generated projects configure their own logging behavior.
- Made Tool and Hub starter projects install and explicitly wire a Console
  logger factory at the client composition root, where developers can replace
  it with their preferred provider.
- Made stalled cluster startup report scoped membership, authority, promotion,
  and transient-failure diagnostics, while one serialized membership-change
  slot and same-term joint-proposal completion let concurrent startup recover
  without weakening prior-term fencing.

## 2026-08-08 — Session-oriented notifications and term-safe promotion

**Key releases:** `Lakona.Game.Server 0.33.30`, `Lakona.Tool 0.32.32`, and
`Lakona.Hub 0.6.35`.

- Removed the connection-scoped callback from generated Hotfix service calls;
  all Lakona.Game business notifications now select a `GameSessionKey` through
  `IClientNotifications`, preserving one interface for routing, admission,
  reliable push, and reconnect behavior while RPC-only callback support remains
  available below the Game layer.
- Made transient joint-consensus learner-promotion replication failures retry
  the same pending log entry only under the originating leader term, preserving
  both-voter-majority safety while term changes remain fail-closed and generated
  three-node clusters can converge.

## 2026-08-07 — Formation-safe recovery and framework-aligned skills

**Key releases:** `Lakona.Game.Server 0.33.27`, `Lakona.Rpc.Server 0.14.17`,
`Lakona.Tool 0.32.29`, and `Lakona.Hub 0.6.31`.

- Retried only definitely unexecuted (`Rejected`) activation-directory sends
  within a small cancellation-aware bound, classified formation races with the
  typed `MembershipUnavailable` result, and kept indeterminate delivery,
  joint-consensus, and prior-term proposal outcomes fail-closed.
- Resumed only same-term ordinary membership proposals through the leader
  control loop, while malformed typed RPC payloads return `BadRequest` with
  stable metadata-only diagnostics and application failures remain
  `InternalError`.
- Aligned the bundled Skill Pack with generated `ActorAccess.Place`,
  application-owned session roles and cleanup, and the current public Skill
  metadata used by both project creators.

## 2026-08-06 — Authoritative contracts, routing, and game ticks

**Key releases:** `Lakona.Rpc.Core 0.13.12`, `Lakona.Rpc.Client 0.12.16`,
`Lakona.Rpc.Server 0.14.15`, `Lakona.Rpc.Serializer.Json 0.11.12`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.13`, `Lakona.Rpc.Transport.Kcp 0.11.30`,
`Lakona.Rpc.Transport.Loopback 0.11.13`, `Lakona.Rpc.Transport.Tcp 0.11.17`,
`Lakona.Rpc.Transport.WebSocket 0.11.19`, `Lakona.Game.Client 0.4.12`,
`Lakona.Game.Server 0.33.16`, `Lakona.Tool 0.32.17`, and `Lakona.Hub 0.6.19`.

- Made `RpcServiceAttribute.NotificationContract` the single association
  authority between an RPC service and its notification contract by replacing
  the reverse `RpcNotificationContractAttribute.ServiceType` pointer with a
  parameterless interface marker, and enforced one-to-one ownership through
  explicit source-generation validation.
- Removed the stale half-cluster discovery path: full game servers now route
  through committed membership and exact node incarnations, membership ingress
  returns one retryable `NotLeader` result with bounded hint following, and
  cluster diagnostics resolve authoritative runtime health options at request
  time.
- Made the Agar server authoritative for input ticks: clients submit intent
  plus their last received server tick, the server assigns input ticks, and
  skipped ticks replay as one batch notification without the concurrent
  in-flight race that dropped one-shot events.

## 2026-08-05 — Bounded runtime lifecycle and focused tooling workflows

**Key releases:** `Lakona.Game.Server 0.33.7`, `Lakona.Tool 0.32.8`, and
`Lakona.Hub 0.6.9`.

- Made framework termination cancel the exact RPC Session lease, close its
  transport, and release endpoint connection capacity without a public closer
  extension point. Non-retained termination removes recovery state immediately;
  retained terminal outcomes are bounded by the exact Session resume deadline, with
  mandatory cleanup of Session indexes and opaque tickets.
- Added fixed-rate structured diagnostics for activation replica read, repair,
  quorum commit, and extra-copy failures without exposing Actor identities or
  introducing high-cardinality metric labels.
- Simplified project tooling surfaces and moved Hub environment, SDK, and
  update lifecycles behind focused, independently tested workflows.

## 2026-08-04 — Role-driven Game server generation

**Key releases:** `Lakona.Rpc.Core 0.13.11`, `Lakona.Rpc.Client 0.12.15`,
`Lakona.Rpc.Server 0.14.14`, `Lakona.Rpc.Serializer.Json 0.11.11`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.12`, `Lakona.Rpc.Transport.Kcp 0.11.29`,
`Lakona.Rpc.Transport.Loopback 0.11.12`, `Lakona.Rpc.Transport.Tcp 0.11.16`,
`Lakona.Rpc.Transport.WebSocket 0.11.18`, `Lakona.Game.Client 0.4.11`,
`Lakona.Game.Server 0.33.3`, `Lakona.Tool 0.32.3`, and `Lakona.Hub 0.6.3`.

- Replaced four independent Game server generator switches with the single
  `LakonaProjectRole` contract for stable App and replaceable Hotfix projects.
- Made the RPC and Hotfix generators derive the same stable namespace from the
  App project's SDK-owned `RootNamespace`, eliminating mismatched binder and
  proxy output without redeclaring the compiler-visible SDK property.
- Added a direct compiler error for unknown `LakonaProjectRole` values so a
  typo cannot silently disable Game server generation or Hotfix validation.

## 2026-08-03 — Clone-ready generation and bounded runtime delivery

**Key releases:** `Lakona.Rpc.Core 0.13.10`, `Lakona.Rpc.Client 0.12.14`,
`Lakona.Rpc.Server 0.14.13`, `Lakona.Rpc.Serializer.Json 0.11.10`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.11`, `Lakona.Rpc.Transport.Kcp 0.11.28`,
`Lakona.Rpc.Transport.Loopback 0.11.11`, `Lakona.Rpc.Transport.Tcp 0.11.15`,
`Lakona.Rpc.Transport.WebSocket 0.11.17`, `Lakona.Game.Client 0.4.10`,
`Lakona.Game.Server 0.33.0`, `Lakona.Tool 0.32.0`, and
`Lakona.Hub 0.6.0`.

- Made Tool and Hub restore exact Unity or Tuanjie dependencies before
  publishing source and track the verified `Assets/Packages` tree; generated
  clients now use framework-owned Session establishment and retain only the
  latest complete world snapshot awaiting the scene thread.
- Made Loopback closure symmetric with bounded directional backpressure and
  scheduled isolated KCP updates from protocol-reported deadlines instead of
  offering every connection work on every scheduler scan.
- Reduced generated notification dispatch to typed and serialized numeric
  contracts, removed dead project-mutation paths, made Hotfix activation order
  deterministic, and surfaced cleanup warnings plus build/version lifecycle
  diagnostics without rolling back an already published generation. Folded the
  Hotfix authoring interface into `Lakona.Game.Server`; generated
  App and Hotfix projects now model one application split for reload, with
  Hotfix inheriting the framework interface through App instead of referencing
  a separate abstractions assembly.

## 2026-08-02 — Bounded game runtime and authoritative multiplayer samples

**Key releases:** `Lakona.Rpc.Server 0.14.12`,
`Lakona.Rpc.Transport.Kcp 0.11.26`, `Lakona.Game.Server 0.32.42`,
`Lakona.Tool 0.31.79`, and `Lakona.Hub 0.5.92`.

- Made disconnects and KCP background faults terminal, released Session and
  admission resources before observers run, and rebuilt disconnected cluster
  RPC clients on demand without ambiguous request replay.
- Bounded Hotfix Timer population, exposed low-cardinality Actor activation
  metadata, and made `[ActorMethod]` and `[ActorIgnore]` authoritative runtime
  and generated-dispatch contracts.
- Moved `Game.Unity.Agar` to server-authoritative frame synchronization, added a
  playable Unity MMO sample, and reduced generated clients to one supported
  multiplayer renderer per engine.

## 2026-08-01 — Deterministic Hotfix startup and bounded reliable push

**Key releases:** `Lakona.Game.Client 0.4.8`,
`Lakona.Game.Server 0.32.37`, `Lakona.Tool 0.31.71`, and
`Lakona.Hub 0.5.83`.

- Made each Hotfix assembly's optional `[HotfixStartup]` class its single
  composition root and stabilized discovery and diagnostic ordering before any
  Actor or service registration executes.
- Replaced per-acknowledgement background RPCs with a client-owned,
  single-consumer reliable-push pump with cumulative coalescing, one in-flight
  call, negotiated deadlines, generation fencing, and owned shutdown.

## 2026-07-31 — Self-forming clusters with bounded connection admission

**Key releases:** `Lakona.Rpc.Server 0.14.11`,
`Lakona.Rpc.Transport.Kcp 0.11.25`, `Lakona.Game.Server 0.32.36`,
`Lakona.Tool 0.31.69`, and `Lakona.Hub 0.5.80`.

- Replaced writable node directories, heartbeats, bootstrap flags, and seed
  lists with replicated membership that self-forms one canonical cluster view,
  recovers learners across leader changes and compaction, and fences unsafe
  eviction or return.
- Made generated `ActorAccess` the business facade for local, startup, and
  cluster-aware placement while keeping activation transactions and Hotfix
  lifecycle behind their hosting owners.
- Added bounded KCP receive backpressure plus RPC connection, pending Game
  Handshake, and handshake-deadline budgets with exactly-once lease cleanup for
  overloaded or silent connections.

## 2026-07-30 — Writer-first RPC hot paths and tighter Hotfix interfaces

**Key releases:** `Lakona.Rpc.Core 0.13.8`,
`Lakona.Rpc.Client 0.12.12`, `Lakona.Rpc.Server 0.14.8`,
`Lakona.Rpc.Serializer.Json 0.11.8`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.9`,
`Lakona.Rpc.Transport.Kcp 0.11.23`,
`Lakona.Rpc.Transport.Loopback 0.11.8`,
`Lakona.Rpc.Transport.Tcp 0.11.13`,
`Lakona.Rpc.Transport.WebSocket 0.11.15`,
`Lakona.Game.Client 0.4.6`, `Lakona.Game.Server 0.32.26`,
`Lakona.Tool 0.31.58`, and `Lakona.Hub 0.5.69`.

- Changed the serializer extension contract to write typed client requests,
  typed server responses, and typed server notifications directly into their
  final pooled RPC envelopes while retaining decoded notification metadata as
  an owned frame slice.
- Kept client notification reception lossless and non-blocking with its
  intentionally unbounded queue, adding coalesced count/byte high-water
  warnings so representative load tests can guide any later overload policy.
- Moved server and Hotfix packaging behind one `Lakona.ProjectSystem` boundary
  shared by Tool and Hub, added a Hub package action beside “Open server”, and
  standardized generated projects on the alphanumeric `LakonaBuildTag` in
  `Server/BuildTag.props`. Full and Hotfix package names now identify their
  kind, BuildTag, and automatic UTC version, refuse collisions, and share one
  deployment authority. Server packing now rebuilds its bundled Hotfix
  abstractions and analyzer during normal packs, reuses the verified Release
  outputs for `--no-build`, and prevents stale binaries from entering local or
  published packages. Removed the no-op
  `FriendOf` metadata so paired App-to-Hotfix assembly grants and analyzer
  rules remain the only internal Actor state access model.

## 2026-07-29 — Explicit boundaries, direct Actor frames, and project-ready generation

**Key releases:** `Lakona.Rpc.Core 0.13.7`,
`Lakona.Rpc.Client 0.12.11`, `Lakona.Rpc.Server 0.14.7`,
`Lakona.Rpc.Serializer.Json 0.11.7`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.8`,
`Lakona.Rpc.Transport.Kcp 0.11.22`,
`Lakona.Rpc.Transport.Loopback 0.11.7`,
`Lakona.Rpc.Transport.Tcp 0.11.12`,
`Lakona.Rpc.Transport.WebSocket 0.11.14`,
`Lakona.Game.Client 0.4.5`, `Lakona.Game.Server 0.32.21`,
`Lakona.Tool 0.31.49`, and `Lakona.Hub 0.5.53`.

- Replaced remaining friend-assembly coupling across RPC hosting, Hotfix
  timers, and ProjectSystem adapters with explicit framework interfaces, and
  made every `ILakonaGameServer` operation a required compile-time contract.
- Narrowed Hotfix service invocation to generated numeric RPC ids and HTTP
  endpoint slots, split generation into product-local modules, and changed
  cross-node Hotfix Actor calls to cached typed MemoryPack codecs that write
  directly into owned RPC envelope buffers without per-call reflection,
  copied payload arrays, or general cluster-message wrapping.
- Tool and Hub now generate projects with the matching official Lakona Skill
  Pack and engine-aware `.gitattributes` rules for .NET, Unity/Tuanjie, or
  Godot repositories.

## 2026-07-28 — Unified runtime and explicit package ownership

**Key releases:** `Lakona.Rpc.Core 0.13.5`,
`Lakona.Rpc.Client 0.12.9`, `Lakona.Rpc.Server 0.14.4`,
`Lakona.Rpc.Serializer.Json 0.11.5`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.6`,
`Lakona.Rpc.Transport.Kcp 0.11.20`,
`Lakona.Rpc.Transport.Loopback 0.11.5`,
`Lakona.Rpc.Transport.Tcp 0.11.10`,
`Lakona.Rpc.Transport.WebSocket 0.11.12`,
`Lakona.Game.Client 0.4.3`, `Lakona.Game.Server 0.32.12`,
`Lakona.Tool 0.31.37`, and `Lakona.Hub 0.5.40`.

- Made `Lakona.Game.Server` the deployment and versioning owner of cluster
  contracts, routing, its private TCP + MemoryPack channel, and the internal
  Hotfix Abstractions and Generators assets; retired their standalone package
  identities while preserving the Hotfix type-identity assembly seam.
- Made Hotfix publication atomic with awaited generation shutdown, made Game
  Session establishment rollback-safe, and reduced startup to one authoritative
  runtime graph with typed actor registration and generated dispatch instead of
  message recording, reflection fallback, or string-dispatched Hotfix state.
- Made `Lakona.Rpc.Core` own its compiler extension, replaced RPC friend access
  with explicit protocol and connection interfaces, and removed the internal
  `Lakona.ProjectSystem` package identity so Tool and Hub remain its release
  owners.

## 2026-07-27 — Simplified authoring and framework-owned cluster RPC

**Key releases:** `Lakona.Rpc.Core 0.13.3`,
`Lakona.Rpc.Client 0.12.7`, `Lakona.Rpc.Server 0.14.2`,
`Lakona.Rpc.Serializer.Json 0.11.3`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.4`,
`Lakona.Rpc.Transport.Kcp 0.11.18`,
`Lakona.Rpc.Transport.Loopback 0.11.3`,
`Lakona.Rpc.Transport.Tcp 0.11.8`,
`Lakona.Rpc.Transport.WebSocket 0.11.10`,
`Lakona.Game.Client 0.4.1`,
`Lakona.Game.Cluster.Rpc 0.6.4`,
`Lakona.Game.Cluster.Rpc.Transport.Tcp 0.1.4`,
`Lakona.Game.Cluster.Rpc.Serializer.Json 0.1.4`,
`Lakona.Game.Cluster.Rpc.Serializer.MemoryPack 0.1.4`,
`Lakona.Game.Cluster 0.5.6`,
`Lakona.Game.Server.Hotfix.Abstractions 0.10.0`,
`Lakona.Game.Server 0.30.0`, `Lakona.Tool 0.31.22`, and
`Lakona.Hub 0.5.22`.

- Removed the obsolete standalone stable-actor generator package and its
  actor-method path, folded the Hotfix runtime into `Lakona.Game.Server`, and
  bundled compiler extensions with their owning packages so generated projects
  no longer select or version analyzer packages independently.
- Folded cluster RPC, TCP transport, and the version-tolerant MemoryPack
  protocol into `Lakona.Game.Server`; generated endpoint serializer choices are
  now client-facing only, while Shared and Server.App retain clear contract and
  concrete-hosting responsibilities.
- Made Linux Hub updates invoke the distribution package manager through
  PolicyKit and wait for the confirmed install result instead of reporting
  success after an `xdg-open` handoff.

## 2026-07-26 — Single-source Hotfix HTTP services

**Key releases:** `Lakona.Game.Server.Hotfix.Abstractions 0.9.0`,
`Lakona.Game.Server.Hotfix 0.14.0`,
`Lakona.Game.Server.Hotfix.Generators 0.11.0`,
`Lakona.Game.Server 0.28.0`, `Lakona.Tool 0.31.15`, and
`Lakona.Hub 0.5.15`.

- Moved Application HTTP declarations beside their handlers in
  `Server.Hotfix`, removed stable App-side HTTP interfaces and user-authored
  numeric method ids, and retained typed warm dispatch through host-assigned
  endpoint slots.
- Made the initial Hotfix generation publish the process-local route manifest;
  management pre-validation and later behavior reloads must preserve service
  names, methods, and routes while listener isolation, admission, deadlines,
  and generation leases remain stable-host responsibilities.

## 2026-07-25 — Explicit server runtime and authoring boundaries

**Key releases:** `Lakona.Game.Cluster 0.5.5`,
`Lakona.Game.Cluster.Rpc 0.6.3`,
`Lakona.Game.Cluster.Rpc.Transport.Tcp 0.1.3`,
`Lakona.Game.Cluster.Rpc.Serializer.Json 0.1.3`,
`Lakona.Game.Cluster.Rpc.Serializer.MemoryPack 0.1.3`,
`Lakona.Game.Server.Hotfix.Abstractions 0.8.5`,
`Lakona.Game.Server.Hotfix 0.13.2`,
`Lakona.Game.Server.Hotfix.Generators 0.10.1`,
`Lakona.Game.Server 0.27.0`, `Lakona.Tool 0.31.14`, and
`Lakona.Hub 0.5.14`.

- Replaced the bespoke management HTTP stack with one root ASP.NET Core
  application, isolated product listeners, bounded request snapshots,
  distributed admission and drain, pinned Hotfix generations, and generated
  typed contracts; Agar exposes its operations behavior through this boundary.
- Removed the SQL-backed cluster-directory package, schema lifecycle, and
  configuration surface; framework membership now has one authoritative
  ephemeral replicated control plane, while durable product data remains
  application-owned.
- Added project-scoped Agent Skills for Application HTTP and business-domain
  server organization, and reorganized Agar's App and Hotfix modules as their
  validated reference layout.

## 2026-07-24 — Server ownership and lifecycle hardening

**Key releases:** `Lakona.Game.Server 0.25.6`, `Lakona.Tool 0.31.11`,
and `Lakona.Hub 0.5.11`.

- Kept `LakonaGameServer.RunAsync` as the sole startup entry point and made
  bootstrap, module, Hotfix, framework, shutdown, provider-disposal, readiness,
  and stable-resource ownership explicitly ordered.
- Removed the obsolete actor kernel, timer subsystem, and compatibility surface,
  collapsing ids, refs, lifecycle, registry, and dispatch into one internal
  mailbox work-item model.
- Made stop admission and terminal drain authoritative and disposal race-safe;
  Agar now creates PostgreSQL and Redis clients only on the data node that owns
  its durable Actors.

## 2026-07-23 — Application resources and durable Agar persistence

**Key releases:** `Lakona.Game.Server 0.25.0`, `Lakona.Tool 0.31.5`,
and `Lakona.Hub 0.5.5`.

- Added automatically discovered stable application modules with pre-provider
  registration, asynchronous startup, deterministic reverse rollback,
  framework-first shutdown, and unified Ready/NotReady lifecycle diagnostics.
- Migrated the Agar sample's durable users to Dapper + Npgsql and its
  leaderboard to Redis, with both adapters owned by `Server.App` and required
  to connect before each node becomes ready.

## 2026-07-22 — RPC connection boundary

**Key releases:** `Lakona.Rpc.Server 0.14.0`,
`Lakona.Rpc.Analyzers 0.5.0`, `Lakona.Game.Server 0.24.0`,
`Lakona.Game.Server.Hotfix.Generators 0.9.0`,
`Lakona.Game.Cluster.Rpc 0.6.1`,
`Lakona.Game.Cluster.Rpc.Transport.Tcp 0.1.1`,
`Lakona.Game.Cluster.Rpc.Serializer.Json 0.1.1`,
`Lakona.Game.Cluster.Rpc.Serializer.MemoryPack 0.1.1`,
`Lakona.Tool 0.31.2`, and `Lakona.Hub 0.5.2`.

- Separated opaque RPC connection identity from transport display names and
  introduced typed/raw registration seams that centralize serialization,
  connection-scoped activation, disposal, notifications, and response encoding.
- Migrated generated, Game, Hotfix, and Cluster binders to
  `RpcConnectionInfo` and `RpcNotificationChannel`; `RpcSession` and direct
  handler registration are now runtime-internal.
- Moved Unity RPC sample contracts to sample-owned `Shared` packages so clients
  and servers compile the same authoritative contract source without a server
  dependency on the client project.

## 2026-07-21 — Implicit Actor placement and explicit runtime composition

**Key releases:** `Lakona.Game.Cluster 0.5.4`,
`Lakona.Game.Cluster.Rpc 0.6.0`,
`Lakona.Game.Cluster.Rpc.Transport.Tcp 0.1.0`,
`Lakona.Game.Cluster.Rpc.Serializer.Json 0.1.0`,
`Lakona.Game.Cluster.Rpc.Serializer.MemoryPack 0.1.0`,
`Lakona.Game.Cluster.Sql 0.4.4`,
`Lakona.Game.Server.Hotfix.Abstractions 0.8.4`,
`Lakona.Game.Server.Hotfix 0.12.4`, `Lakona.Game.Server 0.23.1`,
`Lakona.Tool 0.31.1`, and `Lakona.Hub 0.5.1`.

- Made rendezvous hashing implicit when an Actor has no placement override and
  added `RegisterStartup<TActor, TKey>()` as its Startup-affinity counterpart,
  while retaining selector overloads for product-specific algorithms; made
  activation reconciliation preserve older replica-set records across scale-out
  and added versioned release tombstones for repeated Actor lifecycles.
- Removed the unused node-advertisement seam and made cluster RPC an explicit
  `UseClusterRpc` composition of one bidirectional transport and one serializer
  protocol, with pre-RPC peer negotiation and separately installable TCP,
  JSON, and MemoryPack adapters.
- Made generated servers reference only their selected endpoint and cluster
  implementations, removed the cluster serializer string setting and the
  misleading project persistence selector, and kept project tooling package
  versions aligned.

## 2026-07-20 — Replicated cluster ownership

**Key releases:** `Lakona.Game.Cluster 0.5.2`,
`Lakona.Game.Cluster.Rpc 0.5.1`, `Lakona.Game.Cluster.Rpc.MemoryPack 0.4.1`,
`Lakona.Game.Cluster.Sql 0.4.2`, `Lakona.Game.Server.Hotfix.Abstractions 0.8.1`,
`Lakona.Game.Server.Hotfix 0.12.1`, `Lakona.Game.Server 0.22.1`, and
`Lakona.Tool 0.29.1`.

- Added exact cluster/node incarnation identities, immutable membership views,
  bounded in-memory consensus log and snapshots, election fencing, renewable
  quorum proofs, and one serialized replica lifecycle. Multi-node join,
  joint-consensus promotion/removal, incarnation replacement, Ready descriptor
  refresh, and heartbeat catch-up feed a fail-closed work gate and ordered recovery
  barrier; bootstrap or learner join re-proves the committed view before opening
  Ready traffic.
- Replaced seed hot paths with local membership discovery, exact incarnation
  sending, sticky quorum-replicated Actor activations, receiver fencing, and
  sticky Startup key affinity with separately fenced replica activations while
  retaining custom placement selectors.
- Added self-describing session locators and bounded exact-gateway notification
  batching with a configurable 10 ms default, count/byte limits, per-session
  and process-wide backpressure, while preserving synchronous admission. The
  Room Actor owner returns its own gameplay endpoint directly to
  matchmaking, keeping transport selection in Agar business code and removing
  the sample's separate endpoint Adapter; also removed its cluster Postgres
  setting.

## 2026-07-19 — Session identity simplification

**Key releases:** `Lakona.Game.Abstractions 0.3.0`,
`Lakona.Game.Client 0.4.0`, `Lakona.Game.Cluster.Rpc 0.5.0`,
`Lakona.Game.Cluster.Rpc.MemoryPack 0.4.0`,
`Lakona.Game.Server.Hotfix 0.12.0`, `Lakona.Game.Server 0.22.0`,
`Lakona.Rpc.Analyzers 0.4.0`, `Lakona.Tool 0.29.0`, and
`Lakona.Hub 0.3.21`.

- Removed Game Session `Generation` from public APIs, internal protocol payloads,
  reliable-push metadata, lifecycle events, routing keys, and generated clients;
  the framework now uses the globally unique `SessionId` as the session identity.
- Simplified reliable-push cursor and heartbeat state to be keyed by `SessionId`,
  while retaining independent route-directory versions for cluster ownership.

## 2026-07-17 — Direct Hotfix selectors and reliable Hub workspace

**Key releases:** `Lakona.Game.Server.Hotfix.Abstractions 0.8.0`,
`Lakona.Game.Server.Hotfix.Generators 0.8.0`,
`Lakona.Game.Server.Hotfix 0.11.0`, `Lakona.Game.Server 0.21.0`,
`Lakona.Tool 0.28.1`, and `Lakona.Hub 0.3.15`.

- Replaced generated Actor and timer wrappers with compile-time-checked static
  method selectors, preserving direct IDE navigation and generation-safe Hotfix
  unloading.
- Made Hub project creation and workspace state reliable across restarts,
  renamed project roots, localization, and the default WebSocket, OpenUPM, and
  no-database workflow.

## 2026-07-16 — Generation-scoped Hotfix and responsive game delivery

**Key releases:** `Lakona.Game.Server.Hotfix.Abstractions 0.7.0`,
`Lakona.Game.Server.Hotfix.Generators 0.7.0`,
`Lakona.Game.Server.Hotfix 0.10.0`, `Lakona.Game.Server 0.20.0`,
`Lakona.Tool 0.27.0`, and `Lakona.Hub 0.3.8`.

- Unified Hotfix behaviors, services, lifecycle handlers, components, and timer
  callbacks as generation-scoped DI instances with compile-time classification
  and provider-owned disposal.
- Made generated client notifications use synchronous bounded admission with
  explicit `Accepted` and `Backpressure` outcomes while background FIFO drains
  own routing and delivery, protecting high-frequency Room ticks from slow
  clients.
- Hardened the cross-platform Hub with persistent workspace recovery and
  version-aware discovery and launching for Unity, Tuanjie, Godot, server IDEs,
  and compatible .NET SDKs.

## 2026-07-15 — Native Hub delivery and resilient Hotfix dispatch

**Key releases:** `Lakona.Hub 0.2.12`, `Lakona.ProjectSystem 0.1.7`,
`Lakona.Tool 0.25.27`, `Lakona.Game.Server 0.18.13`,
`Lakona.Game.Server.Hotfix 0.8.4`, and
`Lakona.Game.Server.Hotfix.Generators 0.5.7`.

- Delivered native, warning-clean NativeAOT Hub installers on Windows, macOS,
  and Linux, with final-executable smoke checks and package-manager-safe Linux
  updates.
- Strengthened Hotfix execution by pinning actor calls to one runtime
  generation and preserving serializer-safe reliable notifications.

## 2026-07-14 — Generated runtime and desktop tooling

**Key releases:** `Lakona.Game.Server 0.18.10`,
`Lakona.Game.Server.Hotfix.Generators 0.5.5`,
`Lakona.ProjectSystem 0.1.2`, and `Lakona.Tool 0.25.22`.

- Replaced reflective Hotfix and actor invocation with generated typed dispatch,
  unified actor access behind one injectable root, and removed contention from
  runtime hot paths without weakening lifecycle or ordering guarantees.
- Introduced the Avalonia-based Lakona Hub with shared project inspection and
  creation, editor discovery, language and update settings, and self-contained
  cross-platform releases that bundle the .NET 10 SDK.
- Completed Unity and Tuanjie project-generation baselines and added explicit
  Unity editor-version selection while keeping other engines pinned to their
  supported versions.

## 2026-07-13 — Generated multiplayer projects and local operations

**Key releases:** `Lakona.Game.Server 0.18.8`,
`Lakona.Game.Server.Hotfix 0.8.1`, and `Lakona.Tool 0.25.16`.

- Unified health and local-admin routes on `Lakona:Management:Http`, with
  loopback-safe defaults and migration guidance for generated local servers.
- Made Game Session notifications resolve through the live RPC connection and
  discovered Hotfix host assembly identities, removing generated-project
  callback and assembly-name coupling.
- Improved generated arena projects with server-pushed player state, clearer
  cross-engine gameplay presentation, and reliable Unity-family desktop input
  and window defaults.

## 2026-07-11 — Resilient game runtime and game-first scaffolding

**Key releases:** `Lakona.Game.Abstractions 0.2.7`,
`Lakona.Game.Client 0.3.11`, `Lakona.Game.Server 0.18.2`,
`Lakona.Game.Server.Hotfix 0.8.0`, `Lakona.Rpc.Analyzers 0.3.9`,
`Lakona.Game.Server.Hotfix.Generators 0.5.2`, `Lakona.Tool 0.25.7`,
`Lakona.Cluster 0.5.0`, `Lakona.Cluster.Rpc 0.4.0`,
`Lakona.Cluster.Rpc.MemoryPack 0.3.0`, and `Lakona.Cluster.Sql 0.4.0`.

- Added keyed Startup Actor service groups with application-defined selection,
  replica failover, transactional publication during hotfix reload, and
  compile-time enforcement that non-public actor state remains owned by its
  unique Hotfix behavior.
- Added persistent and remote node and actor directories, unified local health,
  diagnostics, and administration endpoints, and strengthened startup readiness.
- Replaced the default Chat scaffold with a server-authoritative top-down arena
  for Unity, Tuanjie, Godot, and Console, using engine primitives with no art
  assets; added endpoint-scoped reliable push and negotiated 60-second Game
  Session resume for ordered recovery after short network transitions. The
  generated arena across Unity, Tuanjie, and Godot gained a live
  battlefield login, broadcast-style HUD, segmented health, readable input,
  slower monsters, and stronger projectile and hit feedback.

## 2026-07-10 — Unified cluster actor protocol

- Unified actor wire names and node-directed reply delivery, removing synthetic
  reply routes and tightening cluster ownership validation.
- Moved reliable-push sequencing to the gateway that owns the client session.

## 2026-07-09 — Attribute-driven hotfix actor hosting

- Replaced configuration-duplicated actor startup discovery with generated,
  attribute-driven hotfix registration and lifecycle handling.

## 2026-07-08 — Routed actor call API

- Added explicit cluster actor hosting and generated `Local`, `Route`, and
  completion-aware actor call APIs.
- Migrated the Agar sample to generated routing while preserving five-second
  matchmaking and battle entry behavior.

## 2026-06-27 — Runtime configuration and diagnostics

**Key releases:** `Lakona.Rpc.Server 0.13.2`,
`Lakona.Rpc.Analyzers 0.3.3`, and `Lakona.Game.Server 0.8.14`.

- Added JSON-array environment binding and hotfix service-provider fallback.
- Improved generated binder and method names in runtime diagnostics.

## 2026-06-22 — Serializer-neutral cluster RPC

**Key releases:** `Lakona.Cluster.Rpc 0.2.2`,
`Lakona.Cluster.Rpc.MemoryPack 0.1.0`, `Lakona.Game.Server 0.8.4`,
`Lakona.Rpc.Serializer.MemoryPack 0.11.2`, and `Lakona.Tool 0.12.10`.

- Separated cluster RPC contracts from their MemoryPack adapter and aligned
  generated projects with the new package boundaries.

## 2026-06-17 — Transactional project generation

**Key releases:** `Lakona.Tool 0.12.1`.

- Reworked `lakona-tool new` into a transactional full-project generator with
  root documentation, repository metadata, safer ignore rules, and optional Git
  initialization.

## 2026-06-12 — Generated clients and load testing

**Key releases:** `Lakona.Game.LoadTesting 0.1.0`,
`Lakona.Tool 0.10.6`, `Lakona.Game.Server 0.5.2`,
`Lakona.Game.Server.Hotfix 0.2.2`, and
`Lakona.Game.Server.Hotfix.Generators 0.1.3`.

- Added generated console clients and a reusable load-testing package.
- Expanded generated hotfix service discovery and server integration.

## 2026-06-10 — Production network listeners

**Key releases:** `Lakona.Rpc.Transport.Kcp 0.11.15`,
`Lakona.Rpc.Transport.Tcp 0.11.6`, `Lakona.Rpc.Transport.WebSocket 0.11.8`,
and `Lakona.Tool 0.8.21`.

- Added DNS hostname and IPv6 support to TCP, WebSocket, and KCP listeners with
  loopback-safe local defaults.

## 2026-06-07 — Unified Lakona platform

**Key releases:** `Lakona.Tool 0.7.0` and `Lakona.Game.Server 0.4.0`.

- Established the unified project-generation workflow and moved the actor
  mailbox runtime behind the public `Lakona.Game.Server.Actors` boundary.
