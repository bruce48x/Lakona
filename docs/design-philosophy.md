# Design Philosophy

Lakona is a C# game server framework for teams that want shared contracts,
hot-reloadable server logic, actor-owned mutable state, typed RPC, reliable
push, and explicit cluster routing in one product line.

Lakona's game framework is built on two foundations:

- a process-local actor runtime exposed through `Lakona.Game.Server.Actors`
- `Lakona.Rpc` for transport, serialization, bidirectional RPC, and source
  generation

Everything above those foundations exists to make game-server work simpler:
sessions, reliable delivery, cluster routing, standard application HTTP,
hotfix loading, runtime guardrails, and generated project scaffolding.

## Runtime Design Principles

Lakona is designed for a small runtime core, explicit service boundaries,
isolated mutable state, fail-fast behavior, and operationally practical hot
updates. These principles are adapted for the .NET and Unity/Godot ecosystem:

- keep the runtime core small and understandable
- make process and network boundaries visible
- isolate mutable game state behind message queues
- treat hot updates as replaceable behavior over stable state
- fail loudly on invalid topology, lost state, and unsafe configuration
- keep framework scope narrow so games own their own business policy

### Complexity Budget

A framework surface should carry active runtime behavior or a clear extension
contract. Simplification follows the compatibility policy in
[CONTRIBUTING.md](../CONTRIBUTING.md); internal cleanup does not waive published
API commitments.

Maintainers should treat the following as active simplification pressure:

- Remove unused internal options and aliases. Evaluate published options and
  compatibility fields under the contributor compatibility policy before removal.
- Prefer generated, typed binding over stringly runtime lookup for hotfix
  callbacks, actor calls, and service dispatch surfaces.
- Keep process, DI, serializer, cluster, and hotfix-generation boundaries
  visible. Hidden fallback providers, global service replacement, or ambient
  scopes must remain isolated and documented until they can be replaced by an
  explicit boundary.
- Keep Hotfix dependency resolution layered: generation-local registrations
  override the stable root provider, while unshadowed stable application
  services remain available through constructor injection. This is an
  intentional lifetime composition boundary for paired application assemblies,
  not an implicit fallback to replace with a second allow-list or service
  bridge.
- Keep `LakonaGameServer.RunAsync` as the one-command generated-project entry
  point, but do not let it accumulate unrelated startup logic directly. New
  startup responsibilities should be factored behind named composition steps.
- Source generators may generate multiple runtime products, but their internal
  implementation should be organized by product boundary so state accessors,
  RPC service proxies, actor refs, generic actor call helpers, and diagnostics can evolve
  independently.

`LakonaGameServer.RunAsync` is therefore a thin public facade. The internal
bootstrapper owns pre-provider discovery, service composition, validation, and
host construction. The internal node lifecycle owns component startup, initial
Hotfix loading, dependency ordering, and reverse cleanup. The standard Host
lifecycle publishes readiness after all hosted services start and closes
admission before they stop. The runner executes the Host, stops it after a
startup failure, and disposes the provider. Their order
remains explicit and testable instead of becoming another extensibility
contract. Startup, readiness, rollback, and resource ownership are detailed in
[Hotfix Components](./hotfix/components.md#startup).

Complexity review is separate from runtime correctness. Tests can prove that a
capability works without proving that the authoring model is minimal. Generated
starter projects are the strictest user-experience test: if a starter teaches a
concept, that concept should be worth carrying.

## Core Principles

### No Assumed Game Type

Lakona must be suitable for any type of game, including MMORPGs, MOBAs,
minigames, shooters, racing games, and other genres. The framework must not
assume a particular game's business structure or lifecycle.

Applications decide the business meaning, granularity, lifetime, and placement
of Actors, how gameplay progresses, and how business state is persisted and
recovered. Rooms, matches, world regions, and player shards are application
choices, not mandatory framework units. Samples and generated starter games
illustrate possible uses of the infrastructure; their gameplay models do not
define requirements for other games.

Framework capabilities should provide reusable infrastructure across game
types. Architectural simplification must preserve that freedom rather than
require applications to adopt one genre's organization. Keep the complexity
budget small: this principle does not justify speculative extension points or
moving game-specific systems into the framework.

### Simple Core, Explicit Boundaries

Lakona separates the runtime layers:

```txt
Application Hotfix behavior
  -> Lakona game infrastructure: ingress, sessions, reliable push, cluster
     -> ASP.NET Core and Kestrel: management and application HTTP
     -> Lakona.Rpc: bidirectional RPC contracts, frames, and transports
     -> process-local actor runtime: mailbox, lifecycle, call/response
  -> .NET runtime
```

Lower layers do not know about higher layers. The process-local actor mailbox
does not know about networking. RPC does not know about game sessions. Lakona
infrastructure does not contain product-specific gameplay or HTTP rules.

### Stable State, Replaceable Behavior

Hotfix is not a plugin side path. It is the default authoring model for game
business logic.

Long-lived state and shared protocol shape stay in stable assemblies: actor
fields, session ownership, RPC contracts, persistence handles, timers,
diagnostics, and process lifecycle. Application HTTP declarations and handlers
live together in `Server.Hotfix`; the initial generation freezes their
process-local route manifest and stable hosting assigns internal endpoint
slots. Later Hotfix generations may replace behavior but may not mutate that
manifest without a process restart.

Stable resource handles and optional component State belong in Server.App.
Register component-owned stable services through HotfixComponent's optional
ComponentConfigureServices method before root Build; AddServices remains the
host-wide composition entry. Business resource
initialization, operations and graceful closure belong to HotfixComponent in
Server.Hotfix. Start runs once before consumers and Ready; reload replaces logic
while preserving State; final Stop uses the latest generation in reverse
dependency order. No background-task framework or Actor-like mailbox is added.
See [Hotfix Components](./hotfix/components.md).

`Server.App` and `Server.Hotfix` are paired parts of one application, not a
host and an untrusted third-party plugin. Hotfix constructors may therefore
receive stable business interfaces from the root provider without a duplicate
export list. The current generation provider remains a separate object graph
because its dependencies have a different lifetime; it resolves first so a
generation-local registration can deliberately shadow a stable registration.
Generation scopes and dispatch publication still pin in-flight work to one
coherent generation and are independent of this dependency-resolution policy.

Do not propose a stable-service bridge or allow-list merely to restate root
registrations. Such a bridge adds a second source of truth without removing
either service graph or the generation scope. Reconsider an allow-list only if
Hotfix becomes an untrusted extension boundary, different tenants require
service capabilities, or another concrete isolation requirement appears.

This gives live updates without pretending every part of a running process can
be swapped safely. State shape changes still require a stable deployment and a
compatibility tag change.

### Actors Own Mutable Game State

Rooms, players, lobbies, matchmaking queues, leaderboards, and schedulers are
good actor candidates when they own mutable state and need sequential decisions.

An actor is a concurrency boundary, not an entity framework object. Actor state
is stable. Business behavior belongs in hotfix behavior methods that execute
inside actor turns.

### Distributed Calls Must Show Placement Intent

Remote cost must not disappear behind local-looking magic. Actor calls use
generated selectors:

```csharp
await actors.Route<RoomActor>(roomId).CallAsync(static behavior => behavior.JoinAsync, request, cancellationToken);
await actors.Local<RoomActor>(roomId).CallAsync(static behavior => behavior.JoinAsync, request, cancellationToken);
```

`Route(id)` is the normal business path and owns directory lookup plus node
selection. `Local(id)` means this process only after the caller has already
proven local ownership. The behavior method stays explicit, while placement
remains visible.

### Ordered Replay Within One Session Owner

Exactly-once delivery is the wrong default promise for real-time game servers.
While the exact gateway owner and its process-local session state survive,
Lakona reliable push uses monotonically increasing sequence numbers,
a contiguous receive cursor and bounded replay. The client suppresses duplicate
admissions. A gap requires refreshing authoritative state. Receipt alone cannot
prove a business operation completed.

`Accepted` means only that the producer-local bounded queue owns the
notification. Route failure or loss of the gateway process may still result in
zero delivery because the built-in queue and replay history are not durable or
replicated. When that state is lost, the client receives an explicit lost-state
outcome instead of a false continuity guarantee. Applications re-establish
business state from authoritative data after state loss. Cross-owner session
and pending-push recovery is outside the built-in guarantee and is not exposed
as a pluggable storage capability. See [Sessions](./session.md) for the recovery
contract.

### Node Is The Deployment Unit

A node is one OS process. Each Actor declares its role in code; HotfixComponent
types may declare a role, and unmarked components run on every node. Each
process selects the roles it serves through `Lakona:Node:Roles`. One
development process can select all application roles, while production nodes
can select different role sets. See
[Node Roles And Actor Hosting](./configuration.md#node-roles-and-actor-hosting).

### Framework Scope Is Intentionally Narrow

Lakona does not provide:

- account systems or authentication policy
- matchmaking algorithms
- room rules or gameplay simulation
- persistence schema
- reward models, economies, or inventory systems
- client rendering, UI, or physics

Those decisions belong to the game. Lakona provides infrastructure and
guardrails.

## Key Decisions

### Actor Identity

The process-local runtime and cluster-facing actor APIs use the same
string-backed `ActorId`. Game entities therefore keep one readable identity
across the local registry, mailbox diagnostics, directory ownership, and remote
routing, such as `player:alice` or `room:42`.

### Hotfix DLLs

Lakona uses .NET `AssemblyLoadContext` instead of Lua or JavaScript. Hotfix
assemblies can reference stable C# types, use normal debugging tools, and keep
compile-time checks. The tradeoff is intentional: behavior can reload, state
layout cannot casually change under a running process.

### RPC Status

RPC status values describe framework outcomes only. Business failures such as
login rejection, room full, cooldown not ready, or insufficient inventory space
belong in business DTOs.

### Transport And Serializer Choice

Transports and serializers are infrastructure decisions. Gameplay code should
not care whether a contract is carried over TCP, WebSocket, KCP, JSON, or
MemoryPack. Client-facing endpoints remain explicit application choices;
node-to-node cluster RPC is fixed to TCP + MemoryPack by
`Lakona.Game.Server`. The concrete composition contract belongs to
[Cluster](./cluster.md#cluster-rpc-composition).

### Application HTTP

Standard HTTP request/response ingress is a first-class game-server capability,
not an RPC transport. `Lakona.Game.Server` uses one ASP.NET Core host and
Kestrel server for framework Management HTTP and independently configured
Application HTTP listeners.

Payment providers, operations tools, and other HTTP callers do not implicitly
create Game Sessions or gain callback, resume, or reliable-push semantics.
Stable generated binders acquire the current Hotfix generation for each
application request; all product behavior remains in `Server.Hotfix`.
Management routes remain isolated under `/_lakona/**`. See
[Application HTTP](./http.md).
