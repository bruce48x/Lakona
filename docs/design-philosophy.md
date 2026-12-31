# Design Philosophy

Lakona is a C# game server framework built around the idea that game
developers should be able to share C# code between client and server,
change game logic without restarting the server or losing live game state,
and grow from a single process to a distributed cluster while keeping the
same programming model.

Lakona is built on two foundations:

- A process-local actor runtime that gives mutable game state a clear owner
  and a sequential execution model.
- A typed, bidirectional RPC framework that lets clients and servers share
  C# interfaces and data types across network boundaries.

On these foundations, Lakona provides the infrastructure for running and
evolving a live game, including sessions, reliable push, cluster routing,
application HTTP, hot reloading, runtime guardrails, and project scaffolding.
Game developers retain control over their gameplay, data model, persistence,
and deployment topology.

## Core Principles

### No Assumed Game Type

A round-based game might create a room for each match. A persistent world
might keep a region alive for months as players come and go. Both need a way
to coordinate changes to shared state, but each has different rules for
when to create, save, and discard it.

Lakona leaves those decisions to the game. A room, match, or world region
in a sample illustrates one way to use the framework. No game has to adopt
that structure to use Actors, sessions, or RPC.

### Keep the Framework Small

A useful test for a new feature is whether games with different rules can
use it without inheriting one another's policies. Lakona can route a join
request to the node that owns a match. The game decides who can join, how
to balance teams, and where to store the result.

Keep the same separation inside the framework. An Actor mailbox can serialize
work without knowing how a message crossed the network. RPC can deliver a
callback without knowing how a Game Session resumes. Each layer should be
understandable on its own.

Every option or extension point needs a concrete use. A
[generated project](./tool/default-experience.md) makes the cost of each
abstraction visible. Developers can start the server with
`LakonaGameServer.RunAsync` without learning how the host is built or how
components start and stop. Keep those responsibilities separate internally
and preserve [published API commitments](../CONTRIBUTING.md) when simplifying
the framework.

### Share Code Across Client and Server

When both sides of a game need the same definition, developers should be
able to write it once in C#. This applies to RPC interfaces, messages, and
callbacks. It can also apply to gameplay code. For example, a client can
preview a reward using the same calculation the server uses to award it.

Sharing a calculation leaves the server in control of the result. The
server can check the player's eligibility and record the award using data
and rules that never ship to the client.

### Actors Own Mutable Game State

When two players try to take the last seat in a room, one owner must decide
which request succeeds. A room Actor can check capacity and assign the seat
in one turn. The next request observes the updated roster.

An Actor processes one mailbox turn at a time. Choose the boundary around
the decisions that must happen in sequence. A room can own its entire
roster without making every entry a separate Actor. See
[Actors and Hotfix Behavior](./actor.md).

### Stable State, Replaceable Behavior

Changing a room's admission rules should leave its current roster intact.
Lakona makes this separation the default way to write server logic.
`Server.App` holds long-lived state and resources. `Server.Hotfix` contains
the behavior that acts on them.

A turn already in progress finishes under the rules it started with.
Turns that begin after a reload use the new rules against the same state.
Changing the layout of that state requires a new stable deployment and an
updated [BuildTag](./deployment.md). See
[Actor Turns and Hotfix Generations](./actor.md#actor-turns-and-hotfix-generations).

### Make Process and Network Boundaries Explicit

A call that can cross the network has different costs and failure modes
from one that stays in the current process. The caller should be able to
express which kind of call the operation permits.

For an existing room, use `actors.Route<RoomActor>(roomId)` to let Lakona
locate its owner and make the call locally or remotely. Use
`actors.Local<RoomActor>(roomId)` only when the caller has already
established that this process owns the room. Both forms make the choice
visible at the [call site](./actor.md#calling-actors).

### Make Failures Explicit

Reject invalid topology and unsafe configuration before accepting game
traffic. If a required component fails to start, the node must stay unready
and report the cause so operators can correct the problem. See
[Guardrails](./guardrails.md).

The same principle applies during play. When a gateway loses the state
needed to resume a session, it must tell the client. Reporting success
would let the game continue with an incomplete view of the world.

### Keep Deployment Flexible

Developers should be able to run a complete game server in one process
during development and distribute the work across nodes in production.
A room's admission rules should work in either deployment. The game chooses
where rooms may run, and the framework locates the owner of each room.

## Key Decisions

### Actor Identity

The local registry, cluster directory, and diagnostics use the same
string-backed `ActorId`. Generated selectors combine the Actor name and
escaped business key as `<actor-name>/<escaped-key-value>`. Developers can
follow the same logical Actor across nodes and use `ActivationId` to identify
one particular instance. See [Identity and Keys](./actor.md#identity-and-keys).

### Hotfix DLLs

Lakona loads C# assemblies into a collectible .NET `AssemblyLoadContext`.
Developers can use the same compiler, debugger, and stable application
types when writing reloadable behavior. A retired generation can unload
once its work finishes and references to it are released.

`Server.App` and `Server.Hotfix` belong to one application, but their
dependencies have different lifetimes. Each Hotfix generation resolves its
own services first and can use stable services from the application through
constructor injection. A separate export list would duplicate those registrations.
See [Hotfix Architecture](./hotfix/architecture.md#startup-configuration)
and [Hotfix Components](./hotfix/components.md).

### Typed RPC and Source Generation

`Lakona.Rpc` generates typed clients, server bindings, and notification
bindings from shared C# contracts at compile time. A change to a method
signature can surface at affected call sites when developers rebuild.
Published numeric IDs still identify operations on the wire, so clients
and servers built at different times depend on stable IDs and compatible
message formats. See [RPC Architecture](./rpc/architecture.md) and
[Source Generation](./rpc/source-generation.md).

### RPC Status

When two players request the last seat, both RPCs can succeed. One reply
confirms the reservation and the other says the room is full. Both carry
`RpcStatus.Ok`. Other status codes let clients handle framework failures
such as missing methods and server overload consistently across games.
See the [RPC Status Model](./rpc/status-error-model.md).

### Transport and Serializer Choice

Games choose transports and serializers for client endpoints. The same
gameplay contract can serve clients over TCP, WebSocket, or KCP with
compatible serializers such as JSON or MemoryPack. Within a cluster,
Lakona controls both ends of each connection and uses TCP with MemoryPack
so every node speaks the same protocol. See
[Cluster RPC Composition](./cluster.md#cluster-rpc-composition).

### Session Recovery and Reliable Push

A Game Session can outlive its connection. With Reliable Push enabled, the
owning gateway retains a bounded history of sequenced notifications. On
resume, the client reports the highest sequence it has received without a
gap. The gateway replays the missing notifications in order. The client
suppresses duplicates.

If the history no longer covers the gap, the gateway returns
`StateRefreshRequired` instead of replaying a partial history. If the
owner restarts or the client reconnects to another gateway, the result is
`StateLost`. In either case the game must recover from authoritative data.

The queue and replay history live in memory. `Accepted` means the producer
queued a notification locally. Delivery can still fail, and even client
receipt cannot prove that a business operation completed. See
[Reliable Push and Resume](./session.md#reliable-push-and-resume).

### Node as the Deployment Unit

Each node is one OS process. Each Actor type declares a role in code.
A Hotfix component can declare a role or run on every node. Each process
selects its roles through `Lakona:Node:Roles`. For example, a development
node can serve both gateway and battle roles, while production can run
separate groups of gateway and battle nodes. See
[Node Roles and Actor Hosting](./configuration.md#node-roles-and-actor-hosting).

### Application HTTP

A payment provider can send a webhook and receive a response without
establishing a Game Session. Lakona handles these requests through a
separate HTTP interface alongside bidirectional game RPC. HTTP callers
do not acquire callback or replay capabilities.

One ASP.NET Core host serves application and management traffic on separately
configured listeners. The initial Hotfix generation fixes the application
routes for the life of the process. Later generations can replace their
handlers. Framework operations stay under `/_lakona/` on the management
listener. See [Application HTTP](./http.md).
