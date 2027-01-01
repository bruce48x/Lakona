# Actors and Hotfix Behavior

When two players ask for the last seat in a room, the room must decide
which request succeeds. A Lakona Actor owns the roster and processes one
request at a time. The game can change the admission rule while the room
is running and keep the players already in it.

Start with [Your First Actor](#your-first-actor) to build that room. See the
[Execution Model](#execution-model) for ordering and hot reload, or the
[Contract Reference](#contract-reference) for type rules and diagnostics.

## Mental Model

Choose an Actor boundary around decisions that must happen in sequence.
A room can own its whole roster. Players, lobbies, matchmaking queues,
leaderboards, and schedulers can each own other decisions. The game chooses
what to persist and how to recover it after process loss.

An *activation* is one live instance of a logical Actor. It has a bounded
mailbox. Each time the mailbox runs a message, the Actor takes a *turn*.

```mermaid
flowchart LR
    G["Game code"] --> A["ActorAccess"]
    A --> M
    subgraph R["One room activation"]
        M["Mailbox"] --> B["RoomBehavior"]
        B -->|reads and updates| S["RoomActor state"]
    end
    H["Hotfix reload"] -.->|replaces behavior for later turns| B
```

Two assemblies implement one programming model. `Server.App` holds stable
identity and mutable state. `Server.Hotfix` supplies the Behavior that
reads and changes it. Both are required. The Actor defines a concurrency
boundary. It does not impose an ECS or ORM model, persist its state, or
hide a network call behind ordinary object access.

## Your First Actor

In a [generated server](tool/default-experience.md), enable the `battle`
role on a node that can host the room. Use a normal game server with
[cluster routing](#choosing-a-selector), even when all roles run in one
process. The example uses the paired assemblies' existing internal access
and the server project's implicit .NET usings.

### Define the Actor

Put the room, its key, and the messages in `Server.App`. The room owns
the member set. Callers send a player ID and receive a decision.

```csharp
using Lakona.Game.Server;
using Lakona.Game.Server.Actors;
using MemoryPack;

public readonly record struct RoomId(string Value);

[NodeRole("battle")]
public sealed class RoomActor : Actor<RoomId>
{
    internal readonly HashSet<string> Members = new(StringComparer.Ordinal);
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class JoinRoomRequest
{
    [MemoryPackOrder(0)] public string PlayerId { get; set; } = "";
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class JoinRoomReply
{
    [MemoryPackOrder(0)] public bool Accepted { get; set; }
}
```

### Implement the Behavior

Put the rule in `Server.Hotfix`. Checking capacity and adding a player
happen in the same turn. An existing member can repeat the request even
when all four seats are taken.

```csharp
using Lakona.Game.Server.Hotfix.Abstractions;

[HotfixBehaviorOf(typeof(RoomActor))]
public sealed partial class RoomBehavior
{
    public ValueTask<JoinRoomReply> JoinAsync(
        RoomActor self, JoinRoomRequest request)
    {
        var members = self.Members;
        var accepted = members.Contains(request.PlayerId)
            || (members.Count < 4 && members.Add(request.PlayerId));
        return new ValueTask<JoinRoomReply>(
            new JoinRoomReply { Accepted = accepted });
    }
}
```

### Create, Call, and Destroy the Actor

Inject the generated `ActorAccess` into a Hotfix service. Import
`Lakona.Game.Server.Hotfix` for the selectors and their extension methods.
In a method with `ActorAccess actors` and `CancellationToken ct`,
create a fresh room, join it, and retire it when the example ends.

```csharp
var roomId = new RoomId("room-42");
await actors.Place<RoomActor>(roomId).CreateAsync(ct);

var reply = await actors.Route<RoomActor>(roomId).CallAsync(
    static behavior => behavior.JoinAsync,
    new JoinRoomRequest { PlayerId = "alice" },
    ct);

// At the end of the match, the coordinator retires the room.
await actors.Place<RoomActor>(roomId).DestroyAsync(ct);
```

These are three separate operations. `Route` never creates a missing room,
and a failed join does not undo creation. A real coordinator decides when
to clean up on failure. See the [Agar room allocation example](../samples/Game.Unity.Agar/Server/Hotfix/Matchmaking/MatchmakingBehavior.Runtime.cs).
Use [`EnsureAsync`](#creating-and-ensuring-actors) when an existing room
is acceptable.

## Defining an Actor

### State and Behavior

Define the stable class in `Server.App` as `Actor<TKey>` and declare one
`[NodeRole]`. The role determines which nodes may host it. Choose an
[Actor key](#identity-and-keys) that means the same thing wherever the
Actor runs. For example, use the match's room ID, even if every participant
is connected to a different gateway.

In `Server.Hotfix`, bind one partial Behavior class to the stable type with
`[HotfixBehaviorOf(typeof(RoomActor))]`. Put game decisions here. Use field
initializers for collections and values that need no runtime context.
Use [lifecycle hooks](#startup-and-shutdown-hooks) for initialization and
cleanup that need services, timers, game rules, or the Actor context.

### Identity and Keys

Read the business key from `ActorContext.Key`. Parsing `ActorContext.Id`
by stripping the Actor name would leave an escaped value.

| Value | What it identifies | Example use |
| --- | --- | --- |
| `RoomId` | The game's typed key | Pass it to `Place` or `Route`. |
| `self.Context.Key` | The decoded key string | Load the room's saved state. |
| `self.Context.Id` | The logical Actor, including its type | Correlate operations across activations. |
| `self.Context.ActivationId` | This live instance | Recognize a callback from a previous instance. |

The Behavior can read `self.Context.ActivationId` from `[ActorStart]` onward,
including ordinary calls, timers, and `[ActorStop]`. It is available for both
local-only and distributed Actors. For distributed Actors it matches the
Directory record's `ActivationId`.

The value stays unchanged across Hotfix reloads and idempotent `EnsureAsync`
calls. Destroying and recreating an Actor produces a new value even when its
`ActorContext.Id` stays the same. The activation ID is random. It provides
neither version ordering nor durable identity. External storage must enforce
any conditional writes that use it. A context created with the public
constructor has the default activation ID until the framework assigns a
context during hosting.

Actor IDs are global business identities. Keep node IDs, endpoints,
connection IDs, callback state, and RPC sessions out of them. See
[Actor and Method Identity](#actor-and-method-identity) for supported key
types, formatting, and wire compatibility.

### State Access Rules

Stable Actor fields and properties should be `internal` unless they are an
intentional public application contract. `Server.App` grants internal
visibility only to its paired `Server.Hotfix` assembly. The Hotfix analyzer
then limits non-public Actor state to the Actor itself and the unique class
whose `[HotfixBehaviorOf]` targets it. Access from a service, lifecycle helper,
or another Actor's Behavior produces `LAKONA20031` as a build error.
Explicitly public members are not restricted by this diagnostic.

A Behavior may mutate only its target Actor's state. Store long-lived
runtime handles on the stable Actor. Never keep transport or session
callbacks, Behavior instances, or Hotfix delegates there. They can outlive
their connection or keep a retired generation loaded. Use generated
selectors for other Actors and avoid hand-written string dispatch.

### Method and Data Contracts

A public ordinary Behavior method takes the Actor and a request DTO and
returns `ValueTask` or `ValueTask<TResult>`. It has no caller cancellation
token. By default these methods are remotely callable. Property and event
accessors, lifecycle hooks, and timer callbacks are excluded.

Use `[ActorMethod("stable-name")]` to keep a wire name across a C# rename.
Use `[ActorIgnore]` to exclude a public composition helper from generation
and remote dispatch. These attributes are mutually exclusive. An explicit
name must be nonempty.

Requests, replies, timer arguments, and initialization arguments are stable
contracts. Keep Hotfix types out of their serialized graphs. For remote
request and reply DTOs use `[MemoryPackable(GenerateType.VersionTolerant)]`
in a non-Hotfix assembly. Assign explicit `MemoryPackOrder` values and
never reassign them, so later versions can add fields during a compatible
rollout. [Initialization](#initialization-argument-contracts) and
[timer arguments](#timer-argument-contracts) have different serialization
rules.

## Calling Actors

### Choosing a Selector

The generated `ActorAccess` is the single injectable entry point for game
code. First decide whether to call an existing Actor or manage its lifetime.

| Selector | Use it when |
| --- | --- |
| `Route<TActor>(id)` | An existing Actor may be local or remote. This is the normal business path. |
| `Local<TActor>(id)` | You have proved this process owns the Actor and want to bypass route lookup. |
| `Place<TActor>(id)` | You need to [create, ensure, or destroy](#actor-lifecycle) an activation. |
| `Startup<TActor>(key)` | A business key must reach its assigned [Startup Actor](#startup-actors) replica. |

[Generated overloads](#generated-selector-types) bind each ordinary key
type to `Actor<TKey>`. Passing the wrong key type fails compilation.
A Startup selector takes the key type from the group's registration.

**Ordinary calls, posts, and timers never create a missing Actor.**
`Route` requires an Actor Directory, even in a one-node deployment. A
process-local runtime alone supports `Local` and local placement. Actors
marked `[ActorLocalOnly]` skip the Directory and route cache.

### CallAsync and PostAsync

| What the caller needs | `CallAsync` | `PostAsync` |
| --- | --- | --- |
| Wait until the target mailbox accepts the work | Yes | Yes |
| Wait for Behavior execution to finish | Yes | No |
| Receive a result | If the method returns one | Only methods without a result support posts |
| Observe an admission failure, including backpressure | Yes | Yes |
| Observe a later Behavior failure | Yes | Execution-side diagnostics only |

Use `CallAsync` when completion matters, even for a method with no result.
Use `PostAsync` when handing the work to the target mailbox is sufficient.
A remote post waits for the receiving node's acceptance reply. Local and
remote posts have the same completion rule.

For example, a room coordinator needs the join decision. A caller that
has proved local ownership can also queue a later tick if the Behavior
defines a `RunTickAsync` method returning `ValueTask`.

```csharp
var reply = await actors
    .Route<RoomActor>(roomId)
    .CallAsync(
        static behavior => behavior.JoinAsync,
        request,
        cancellationToken);

await actors
    .Local<RoomActor>(roomId)
    .PostAsync(
        static behavior => behavior.RunTickAsync,
        tickRequest,
        cancellationToken);
```

The method selector must be a direct static lambda in the form
`static behavior => behavior.MethodAsync`. This keeps Go to Definition pointed
at the implementation and binds method identity without retaining an old
Hotfix generation. Only the executing node constructs the
Behavior and resolves its dependencies.

### Calling Other Actors

To update the current Actor, continue the turn directly using `self` and
Behavior helpers. To reach another Actor, use `ActorAccess` and choose
whether to wait for completion. A self-post queues a later turn. Waiting
for that turn to finish from the current turn can deadlock. See
[Cross-Actor Calls and Circular Dependencies](#cross-actor-calls-and-circular-dependencies).

## Execution Model

### Mailboxes and Actor Turns

Each activation runs one mailbox turn at a time. Calls, posts, lifecycle
hooks, and timer callbacks all follow that rule. Different Actors can run
concurrently. In the room example, only one join can check and fill the
last seat. A second join runs against the updated roster.

Mailbox capacity is bounded. A full mailbox can reject a call or post
before the Behavior runs. Treat acceptance, execution, and receipt of a
reply as separate events.

Within a turn, await each call to the same Actor before starting another.
An inline call may itself await a nested call. Two unfinished calls from the
same parent would mutate one instance concurrently, so the second fails with
`InvalidOperationException` before acceptance. Replace parallel self-calls
with sequential awaits. Use `PostAsync` to schedule a later turn when no
immediate result is needed. The mailbox waits for any started inline child
to finish even if its parent returns or throws early.

### Asynchronous Execution

When a Behavior awaits an incomplete operation, the thread can run other
work. The Actor keeps its turn until the returned
`ValueTask` completes. Other queued messages for that activation must
wait, including timer ticks. Keep state changes inside that turn. Work
that continues independently after the method returns cannot rely on
mailbox serialization.

### Cross-Actor Calls and Circular Dependencies

A call waiting for a reply carries a chain of dependencies. If A waits
for B and B calls back into A, the runtime rejects the cycle.

A local post starts a fresh wait chain when its turn runs. After the
sender's turn ends, the posted work can call the sender back, including
after a series of posts or a self-post. Trace context still propagates.
Never hold the sender's turn open by waiting on an application-defined
completion signal from posted work. The runtime cannot track that
dependency.

Local cycle detection follows live waits. A post starts an independent chain,
and a caller that timed out or canceled its wait no longer blocks a later
callback. An inner caller still waiting for a reply remains in the chain.
Diagnostics keep the original causal path. A synchronous destroy that would
wait on its own turn is rejected before closing admission or stopping timers.
Use `RequestDeactivation` for voluntary self-deactivation. A queue timeout
reports one failure to the sender without publishing a second fault to a
response task for work that was never accepted.

### Actor Turns and Hotfix Generations

A turn acquires its Hotfix dispatch snapshot when execution begins and
uses it through completion, including across `await`. Reload changes the
Behavior for later turns and preserves the stable Actor instance.

```mermaid
sequenceDiagram
    participant M as Room mailbox
    participant R as Room Actor
    participant H as Hotfix
    M->>R: Begin Alice's join with V1
    Note over M: Bob's join waits in the queue
    H->>H: Publish V2
    R-->>M: Finish Alice's turn with V1
    M->>R: Begin Bob's join with V2
    Note over R: Same roster, new rule
```

This rule applies equally to local and remote posts. Remote admission validates
the method and decodes the stable request DTO without keeping that generation
leased for the queue's lifetime. A method removed before execution fails through
the mailbox's normal failure path. The runtime cannot fall back to an older
generation. Post acceptance still acknowledges enqueueing, not business success.

### Cancellation and Timeouts

Cancellation can prevent admission. After admission a timeout or
cancellation stops the caller waiting, but queued or executing work
continues. No side effects are rolled back. A remote caller can lose the
acceptance reply and still have its work executed. Retrying blindly can
duplicate a change. See [Retry and Idempotency](#retry-and-idempotency).

For a cancellable game operation, give it an operation ID and define a
separate cancellation command. Framework cancellation for lifecycle hooks
and timers is independent of ordinary caller cancellation.

A remote invocation's absolute deadline includes activation lookup, stale route
refresh, connection acquisition, encoding and the wait for a reply. Lookup and
transport share one local monotonic budget. A timeout or caller cancellation
during lookup is known to precede dispatch, even on a refresh that followed a
definitive rejection. A late reply cannot extend the wait or cancel an already
accepted turn.

Initial placement and the first Startup Actor selection precede creation of the
remote invocation. Bound those with the caller token. Once a Startup Actor has
made a remote attempt, subsequent selection and remote attempts reuse the
original deadline. An entirely local selection does not start a remote timer.

## Actor Lifecycle

### Creating and Ensuring Actors

Use `actors.Place<TActor>(key)` for explicit lifecycle operations. Choose
the operation by deciding what an existing activation means to the game.

| Operation | Absent | Already active |
| --- | --- | --- |
| `CreateAsync` | Create a new activation. | Fail, even if a concurrent caller won ownership. |
| `EnsureAsync` | Create and wait for readiness. | Reuse the existing activation. |
| `DestroyAsync` | Succeed without doing work. | Retire only the exact activation found. |

`CreateAsync` requires absence across the cluster. `EnsureAsync` and
`DestroyAsync` are idempotent. A delayed destroy cannot retire a replacement
that has since taken the same key.

Create and Ensure carry the Hotfix version that minted the lifecycle
capability. The selected owner rejects an obsolete generation before creating
state. Destroy remains valid across a Hotfix reload when its exact activation
proof still matches, so replacing Behavior cannot strand an activation that
must be released.

### Initialization Arguments

**A successful ensure means the Actor is ready. It does not guarantee
that this caller's input was applied.** Only the request that starts a
new activation supplies its initial state. An already active Actor keeps
its current state.

At the call site, pass a stable DTO such as `PlayerSnapshot` to `EnsureAsync`.

```csharp
await actors.Place<PlayerActor>(playerId).EnsureAsync(initialSnapshot, cancellationToken);
```

In the player's Behavior, declare `ActorStartCall<TArgs>` on the matching
`[ActorStart]` hook. This hook uses the supplied snapshot when present and
loads the player's data from the store for a parameterless activation.

```csharp
[ActorStart]
public async ValueTask StartAsync(PlayerActor self, ActorStartCall<PlayerSnapshot> call)
{
    self.Data = call.TryGetArguments(out var snapshot)
        ? snapshot
        : await _store.LoadAsync(self.Context.Key, call.CancellationToken);
}
```

`PlayerActor`, `PlayerSnapshot`, and the store are application types.
`TryGetArguments` distinguishes supplied input from a parameterless
activation. `EnsureAsync(ct)` and untyped `ActorStartCall` hooks remain
valid for parameterless activation.

The owner receives a detached MemoryPack snapshot even for local activation.
The serialized limit is one MiB, subject to any tighter transport limit.
A missing, untyped, or incompatible hook fails a new activation that has
input. Validation and startup use the same Hotfix snapshot. Reload after
successful startup neither repeats nor invalidates initialization.

The Directory never stores or replays this input. After an Actor has
progressed and retired, resubmitting its initial snapshot can restore
stale state. See [Initialization Argument Contracts](#initialization-argument-contracts)
for nested DTOs, formatters, and validation.

### Startup and Shutdown Hooks

Define each hook on the matching Behavior. The stable Actor has no
activation or deactivation overrides. Each phase has one application
entry point.

```csharp
[ActorStart]
public ValueTask StartAsync(RoomActor self, ActorStartCall call) => default;

[ActorStop]
public ValueTask StopAsync(RoomActor self, ActorStopCall call) => default;
```

1. Creation attaches the stable Actor to its runtime context. A distributed
   activation acquires Directory ownership. The Actor opens for ordinary
   work only after startup succeeds.
2. Destruction closes admission and drains accepted work before running
   `[ActorStop]`. A racing call is rejected. It cannot queue behind shutdown
   and reopen the Actor.
3. The runtime conditionally releases the exact Directory claim and removes
   the activation. A stop-hook exception is reported while cleanup continues.

The mailbox records completion of `[ActorStop]` for each activation. A retry
waits behind a running hook and skips a hook that already finished, even if
the first caller timed out or cancelled its wait. A hook skipped before entry
or interrupted by cooperative cancellation may run on retry. Make external
effects idempotent across interrupted attempts and process restarts.

### Destruction and Self-Deactivation

An external coordinator uses `Place(id).DestroyAsync()`. An Actor deciding
that its own lifetime has ended calls `self.Context.RequestDeactivation()`
during an active turn. Failure of the turn discards the request. After a
successful reply, the runtime closes admission and schedules normal
destruction.

### Concurrent Creation and Failure Recovery

**Concurrent ensures.** Requests that reach the owner during the same
startup attempt can join its task. They await the same result. The first
request might be parameterless, and concurrent calls need not reach the
same attempt. Cancelling a follower stops only that wait. The initiating
operation retains its own cancellation and drain rules.

**Readiness.** Directory ownership may precede completion of `[ActorStart]`.
A clustered ensure confirms readiness at the exact owner and activation.
Even a parameterless ensure may need an extra remote round trip.

**Failed startup.** Waiters on that attempt receive the failure without
automatic retry. Failed creation drains accepted work, releases the exact
claim, and removes the instance without running `[ActorStop]`. A timeout
or cancellation of the start wait does not prove the hook has finished.
The owner must keep the claim until that work finishes.

**Later attempts.** A request that previously saw no Directory entry may
arrive after cleanup and start a new attempt with its own input. An explicit
retry can do the same. Make external effects of `[ActorStart]` safe to
repeat across instances. Cleanup cannot undo a committed database write.
A successfully running instance is never reinitialized by ensure.

If the runtime cannot confirm drain or exact release, it keeps admission
closed and retains the fenced claim for recovery or a later destroy retry.
See [Activation Ownership](#activation-ownership).

## Startup Actors

### Registration

A Startup Actor group runs one stateful replica on each eligible node.
`Startup<TActor>(key)` binds a business key to one exact replica. Use it
when a queue or leaderboard needs a stable owner. Stateless load balancing
and virtual activation on demand would give different ownership guarantees.

The Actor's `[NodeRole]` and the node's `Lakona:Node:Roles` determine capable
hosts. Register the group in the Hotfix assembly's single optional
startup root.

```csharp
[HotfixStartup]
public static class GameHotfixStartup
{
    [HotfixConfigureActors]
    public static void Actors(ActorHostBuilder actors)
    {
        actors.RegisterStartup<MatchmakingActor, MatchmakingQueueId>();
    }
}
```

### Key Affinity

The parameterless registration uses rendezvous hashing for the first owner.
Pass a selector to `RegisterStartup<TActor, TKey>(selector)` when the product
needs another initial placement policy. Policy changes affect only keys without
an existing affinity unless the product performs an explicit migration.

Startup affinity guarantees at most one live owner for each Actor type and
business key. Node joins, load changes, candidate ordering, selector changes,
and Hotfix publication do not move an existing key while its exact owner
incarnation remains live. An unreachable or indeterminate owner is not treated
as dead. Ambiguity fails closed. Lakona selects a replacement only
after Membership commits the removal of that incarnation.

Startup affinity v1 accepts the scalar keys described in [Identity and
Keys](#identity-and-keys) and wrappers whose only serialized property is their
public scalar `Value`. Ignore non-identity metadata with `[JsonIgnore]` when
designing a new wrapper. The initial selector may use other hints, but they
cannot create another affinity for an existing key.

The v1 identity retains the existing scalar or single-property JSON bytes.
A hidden or renamed `Value`, extra serialized fields, polymorphic shape or
custom representation can collapse distinct keys or split one key across
owners. Such a declaration fails before advertising a replica. For existing
deployments, stop and drain the old group, reconcile any split or merged
business state and retire the old affinities before changing the key shape.
Do not deploy that change as an in-place Hotfix or mix the two representations.

### Ownership and Failover

A pending affinity reserves the original target and generation for recovery.
Delivery waits for the exact replica to confirm retention. If its reply is
lost, the next call can retry retention for that generation. A delayed reply
cannot move the key back after failover. A withdrawn or incompatible
descriptor pauses calls while the owner stays in Membership. After rollback
the same owner can serve the key again. Calls resolve the existing replica
activation. Only replica creation may acquire a missing directory claim.

Hotfix publication replaces Behavior on the existing replica without changing
its affinity identity. An incompatible Behavior change requires explicit state
migration or unavailability. A parallel owner would violate affinity. Failover
preserves single ownership but does not preserve process-memory Actor state.

The framework advertises a replica only after `[ActorStart]` succeeds and
withdraws it before removal. Detailed affinity partitioning, recovery, and
Membership transitions belong to
[Startup Actor Affinity](cluster.md#startup-actor-affinity) and
[Affinity Shard Recovery](cluster.md#affinity-shard-recovery).

## Timers

### Creating and Canceling Timers

Create timers in a turn of the owning Actor. For example, add an
`internal TimerId TickTimer` field to the room in `Server.App`, register a
periodic timer from a Behavior method, and put the callback on that
Behavior. Timer types live in `Lakona.Game.Server.Hotfix.Timers`.

```csharp
[ActorStart]
public ValueTask StartAsync(RoomActor self, ActorStartCall call)
{
    self.TickTimer = self.CreatePeriodicTimer(
        static (RoomBehavior behavior) => behavior.OnTimerAsync,
        TimeSpan.Zero,
        TimeSpan.FromSeconds(1));
    return default;
}

[ActorTimer]
private ValueTask OnTimerAsync(
    RoomActor self,
    TimerTick tick)
{
    return default;
}
```

`CreateOnceTimer` omits the period. Both creation methods register
synchronously and return `TimerId`. Store the id in stable Actor state only
when early cancellation is needed. `DestroyTimer` is synchronous and prevents
future delivery without waiting for a callback already running.

Creation and cancellation require the owner's active turn and Hotfix
scope. An async callback can do either after an `await`. Its scope lasts
until the returned `ValueTask` completes, faults, or is canceled. Destroying
a missing or completed timer is harmless. Canceling another activation's
timer is rejected.

### Passing Arguments

Use the overload without arguments when the callback only needs Actor state.
`TimerTick` exposes `TimerId` for cancellation. These registrations carry no
business payload and skip argument serialization and reconstruction. For the
`TArgs` overloads, pass the argument after the timing values
and declare `TimerTick<TArgs>` to receive a creation-time snapshot. Each periodic
tick reconstructs that snapshot. Changes to `tick.Args` do not carry forward.
Keep evolving state on the Actor. Both forms retain the same activation ownership,
mailbox ordering, cancellation and current-generation dispatch semantics.

For supported data shapes, serialization checks, and concrete type rules,
see [Timer Argument Contracts](#timer-argument-contracts).

### Execution and Scheduling

Each timer has at most one pending or running callback. For a periodic timer,
the next due time is `max(actualStart + period, completion)` using a monotonic
clock. Slow callbacks do not build a historical backlog. Queue pressure delays
accepted callbacks rather than silently dropping them. Callback failures are
reported without retrying that execution. Periodic timers continue with their
next round, while one-shot timers end.

Timers live in process memory. They cannot guarantee exactly-once business
effects. Plan for application recovery after process loss or use a durable
scheduler. See [Timer Configuration](configuration.md#timers) for capacity
and [Observability](observability.md#instrumentation-scopes) for diagnostics.

An `ActorStart` hook can register a timer. A tick due during startup waits
outside the mailbox until that exact activation opens admission. It uses no
mailbox slot while waiting. Failed or canceled startup discards pending ticks,
including when a new Actor later takes the same ID. Do not wait for a tick
from inside the startup hook.

A callback failure belongs to that execution. Failure of the scheduling or
dispatch infrastructure closes registration, cancels further dispatch and
requests host shutdown. Starting the failed scheduler again is rejected.
Shutdown reports the original failure even if a logger or observer fails.
Stopping joins both workers, admitted callbacks and cancellation handlers
before clearing registrations. Canceling one caller's wait leaves cleanup
running. Concurrent disposers share one final result and release diagnostics
and the cancellation source only after this drain.

Nested timer scopes use the nearest live lease in the current callback and
Actor turn. Only the invoking flow restores the scope outside that callback.
Releasing an inner scope from another task restores the active parent,
including a parent still running on a previous Hotfix generation. Releasing a
middle scope cannot displace a live child. A task that outlives its turn can
neither create nor cancel timers through the captured context.

### Hotfix and Actor Lifetime

A timer belongs to one exact activation. Stopping it cancels future
callbacks. A pending tick cannot reach a replacement with the same key.

An `[ActorTimer]` method returns `ValueTask` and accepts either
`(ActorType, TimerTick<TArgs>)` or `(ActorType, TimerTick)`. Even a public
timer callback is excluded from Actor RPC. It cannot also declare `[ActorMethod]`, `[ActorIgnore]`, `[ActorStart]`,
or `[ActorStop]`. Registrations retain serialized arguments and method
identity, never a Hotfix delegate. The callback acquires the current generation
when its mailbox turn begins.

Timer callbacks follow their owning Actor's `NodeRole`, using the same local
role filter as ordinary methods and lifecycle hooks. Initial load and reload
exclude non-local callbacks before Behavior activation and dependency checks.
Local Behaviors still require all their component dependencies to be enabled.

When migrating an existing callback from `TimerTick<TArgs>` to `TimerTick`,
cancel and recreate its timers, or restart the owning activation during rollout.
The argument type participates in the method identity, so a Hotfix reload alone
does not redirect registrations made against the old signature. Keeping existing
generic callbacks requires no migration.

## Failure Handling

### Call Failures

Generated `CallAsync` operations return the Behavior reply on success and
throw `ActorCallException` with a structured `ActorCallStatus` on failure.

```csharp
try
{
    var reply = await actors
        .Route<RoomActor>(roomId)
        .CallAsync(
            static behavior => behavior.JoinAsync,
            request,
            cancellationToken);
}
catch (ActorCallException ex)
    when (ex.Status == ActorCallStatus.ActorNotFound)
{
    // The room has gone away or was never created.
}
```

Statuses distinguish missing or expired routes, timeout, backpressure,
unavailable Behavior, unavailable node, serialization failure,
deserialization failure, execution failure, and cancellation. If a remote
Behavior throws an unexpected exception during a call, the wire status is
`ExecutionFailed` and the caller receives `ActorCallException` with
`Status == ActorCallStatus.Failed`. An unreachable target node produces
`NodeUnavailableException`. Transport exceptions are translated
at the Actor boundary so application code does not catch private cluster-RPC
exceptions.

An absent target produces `ActorNotFound`. Timers never resolve or
recreate an Actor by ID. A business rejection such as a full room belongs
in the reply. For a post, only failures through admission reach the caller.

Local `IActorRuntime.AskAsync<TActor, TResult>` and remote reply conversion
accept a successful `null` reply for reference types and `Nullable<T>`.
Non-null replies must match the requested type. `null` cannot represent a
non-nullable value type. Nullable reference annotations (`string` versus
`string?`) are compile-time checks, not distinct runtime reply types.
Handler failures and cancellation remain failures, not successful null replies.

### Placement Failures

Business placement errors surface as `ActorPlacementException`. Framework
integration may receive typed `ActorHostingException` cases for duplicate
hosting, type mismatch, remote ownership, Directory unavailability, or stop
failure. These are activation failures, not call failures.

### Retry and Idempotency

Automatic retry is permitted only when local or remote evidence proves the
Behavior did not enter its mailbox. A stale exact route may be invalidated,
resolved again, and retried once under that proof. Timeout, disconnect,
cancellation, and any other failure after possible execution are indeterminate
and are not retried automatically. A rejection belongs to a single dispatch.
When an accepted turn observes a downstream actor missing, the caller still
receives the failure, but the outer operation cannot be retried on that
evidence. This also applies to reentrant calls and local Startup Actor selection.

For operations with external effects, reconcile an unknown outcome or
use a game-owned idempotency key before retrying. In particular, distinguish
a failed wait from a failed operation.

## Diagnostics and Observability

Default Actor diagnostics expose aggregate Actor-type and mailbox counts, not
per-Actor identity or request state. Metrics and default diagnostic JSON must
not include Actor ids, message payloads, request values, session ids, tokens,
or user identifiers. Metric collection reads maintained aggregate counters. It
must not enumerate every live mailbox during a scrape.

Low-cardinality fields may include Actor type, message type, timeout reason,
queue totals, and processed, rejected, or slow-message counts.

Concrete meters, activities, tags, dashboards, and alert guidance belong to
[Observability](observability.md).

## Contract Reference

### Actor and Method Identity

Supported keys are `string`, `bool`, `char`, the signed and unsigned 8-, 16-,
32-, and 64-bit integer types, `Guid`, and enum values with nonnegative numeric
values. A wrapper may expose a public readable, non-indexed `Value` property
of one of these types. Its value must not be null. Other key types are rejected.
Formatting is culture-independent, and the formatted key is URI-escaped in
the canonical identity.

```text
<actor-name>/<escaped-key-value>
```

For example, with the corresponding Actor names pinned, these are logical
identities for a player, a queue, a room, and a leaderboard.

```text
user/player-123
matchmaking/default
room/room-456
leaderboard/current
```

Use `[ActorName]` to pin a long-lived Actor wire name and `[ActorMethod]` to pin
a method wire name. Actor, request, and result type identities remain part of
the generated method id.

Generated selectors and the [Hotfix manifest](hotfix/architecture.md#contract-discovery)
use the same Actor method keys and IDs. The loader verifies the key hash before
registering the generated ID.
Array identities preserve their rank and use the element type's assembly. Nested
generic identities include all enclosing type arguments, from outermost to
innermost. This applies to both request and result types. The wire serializer
determines which of these types can be sent over the network.

### Generated Selector Types

Each key type gets a generated overload. For example, the room's selectors
accept a `RoomId`. A group registered with a `string` affinity key gets
a separate Startup overload.

| Example on `ActorAccess` | Result | Constraint |
| --- | --- | --- |
| `Route<TActor>(RoomId id)` | `ActorRoute<TActor>` | `TActor : Actor<RoomId>` |
| `Local<TActor>(RoomId id)` | `LocalActor<TActor>` | `TActor : Actor<RoomId>` |
| `Place<TActor>(RoomId id)` | `ActorPlacement<TActor, RoomId>` | `TActor : Actor<RoomId>` |
| `Startup<TActor>(string key)` | `StartupActor<TActor, string>` | `TActor : Actor` |

### Initialization Argument Contracts

Use a concrete, non-generic MemoryPack class from a stable assembly as
the root of `ActorStartCall<TArgs>`. Use version-tolerant layout and
explicit field orders as for [Actor messages](#method-and-data-contracts).
The [compiler checks](#compiler-diagnostics) cover the root. Nested
members still need serializable types. For example, put all three of
these types in App or a stable shared project.

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class CharacterStartArgs
{
    [MemoryPackOrder(0)] public CharacterSnapshot Snapshot { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class CharacterSnapshot
{
    [MemoryPackOrder(0)] public string Name { get; set; } = "";
    [MemoryPackOrder(1)] public List<InventoryItem> Items { get; set; } = new();
    [MemoryPackOrder(2)] public Dictionary<string, int> Stats { get; set; } = new();
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class InventoryItem
{
    [MemoryPackOrder(0)] public int ItemId { get; set; }
    [MemoryPackOrder(1)] public int Count { get; set; }
}
```

| Responsibility | Validation |
| --- | --- |
| Lakona analyzer | Root shape, marker and statically known Hotfix ownership at the startup hook |
| Lakona runtime | Root contract and load context, input size, sender/receiver contract identity, activation readiness and rollback |
| MemoryPack generator | Serializable members, nested DTO definitions, collection element/value types and MemoryPack layout rules |
| Application integration tests | Runtime formatter registration, actual values/polymorphism, deployed schema compatibility and round trips |

Custom member formatters are supported through MemoryPack's
`MemoryPackCustomFormatterAttribute<T>` or formatter/provider APIs. A registered
external member may need `[MemoryPackAllowSerialize]`. That attribute suppresses
the generator diagnostic, but does not install a formatter. Register provider
formatters before serialization on callers and before deserialization on owners.
Keep contracts, formatter implementations and registrations in stable assemblies.
Do not put collectible Hotfix types in process-wide formatter caches. The root
still requires `[MemoryPackable]`. Wrapping an external value in a stable root DTO
does not remove its member serialization obligations. See the upstream
[MemoryPack formatter documentation](https://github.com/Cysharp/MemoryPack#customformatter).

See the executable examples for [nested DTOs](../tests/Lakona.Game.Testing.Fixtures.App/CounterActor.cs),
a [custom member formatter](../tests/Lakona.Game.Testing.Fixtures.App/CounterExternalId.cs),
and [local and cross-node activation](../tests/Lakona.Game.Testing.Tests/ActorClusterLifecycleTests.cs).
They exercise real ensures and calls, detached nested data, formatter
output, reuse, failed startup, and retry. For the complete artifact
loading path, see [public host integration testing](contributing/testing.md#full-application-host-tests).

### Timer Argument Contracts

Timer registrations store JSON snapshots. Their argument types, including
array elements and generic arguments, must come from stable assemblies
such as `Server.App`. Hotfix-private dependencies cannot own them.

The only generic root allowed is a nullable supported scalar. Wrap a
collection in a stable named DTO. Supported data consists of scalar
values (including enums, `Guid`, dates, and `TimeSpan`), single-dimensional
zero-based arrays, nested `List<T>` values, and concrete DTO classes using public
properties. Public fields, `object`, interfaces, delegates, abstract types,
custom structs, and unsupported framework types are rejected, including when
nested in DTO properties. Declared type traversal is bounded to 32 levels.
Self-referential DTO declarations remain valid. Validation does not execute
DTO constructors or getters. Actual reference cycles, excessive payload depth,
and changes to serialized properties during reconstruction are rejected by the
registration-time round-trip check. The check encodes the original value graph
once and compares that JSON with the reconstructed value's JSON. Object
equality plays no part in the check. DTO getters must expose data without side effects.

Timer arguments do not support polymorphic values. Each non-null DTO, array,
and list must have exactly its declared type, including nested
properties and collection elements. Nullable scalars remain supported. A
mismatch fails registration with the value path and both types instead of
silently dropping derived properties. `sealed record` and `sealed class` are
recommended. Inherited DTO declarations also work when the argument is
declared as its actual concrete type.

For example, if a base-typed property holds a derived DTO, declare the
concrete type throughout the callback and registration or copy the intended
data into the declared DTO. The same rule applies to collection elements.

### Compiler Diagnostics

| Diagnostic | How to address it |
| --- | --- |
| `LAKONA20011` | Move business methods from the stable Actor to its Behavior. |
| `LAKONA20031` | Access non-public Actor state only inside the Actor or its matching Behavior. |
| `LAKONA20055`, `LAKONA20056` | Check the timer argument declaration and its nested types against the [timer contract](#timer-argument-contracts). |
| `LAKONA20064` | Check the root type, assembly, and marker on `ActorStartCall<TArgs>`. |

Keep the Game.Server compiler extension enabled in Hotfix projects.
`LAKONA20064` requires a concrete class with `[MemoryPackable]` outside
Hotfix. Neither the root nor its containing types may be generic. The
analyzer reads the project's `LakonaProjectRole` and referenced assembly
role metadata. It reports the type, assembly, violated constraints, and
repair hints.

Runtime scanning and serialization still validate the actual load context.
An unmarked reference cannot establish that a type lives outside a
collectible assembly. Timer declarations are also checked against the
candidate's load context before publication.

Generated Actor source explicitly enables its nullable context, independently
of the consuming project's nullable setting. Optional module resolution retains
its nullable return annotation. Consumers do not need to suppress CS8669 for
framework-generated code.

### Upgrade Notes

| Game.Server | Compatibility action |
| --- | --- |
| 0.53.32 | Rebuild Hotfix to regenerate the local `Route.PostAsync` fast path. Use `CallAsync` wherever code relied on waiting for the Behavior or catching its exception. |
| 0.53.14 | Fix statically invalid `ActorStartCall<TArgs>` roots flagged by `LAKONA20064` at compilation. |
| 0.53.12 | Upgrade every participating node before using initialization arguments. The new lifecycle RPC also confirms readiness. Older nodes reject the method. This does not imply mixed-version support. |
| 0.49.26 | Replace polymorphic timer values with the declared concrete type. Existing non-polymorphic DTOs and the JSON format remain compatible. |

## Runtime and Cluster Internals

### Activation Ownership

Game code uses one public Actor model in `Lakona.Game.Server.Actors`. Its
mailbox is an execution mechanism. There is one local authority for the
Actor instance, lifecycle state, Directory claim, and mailbox of each
`ActorId`.

```mermaid
flowchart LR
    B["Game business code"] --> A["Generated ActorAccess<br/>business-facing facade"]
    A --> Q["Call an existing activation"]
    A --> P["Create, ensure, or destroy"]
    Q --> C["ActorActivationCatalog<br/>one local authority per ActorId"]
    P --> C

    subgraph Cell["One Actor activation"]
        S["Stable Actor instance<br/>identity and mutable state"]
        M["Mailbox<br/>bounded sequential dispatch"]
        H["Current Hotfix Behavior<br/>game decisions"]
        M --> H --> S
    end

    C --> Cell
    D["Membership and Actor Directory"] -.-> Q
    D -.-> P
```

The programming model above is authoritative for game code. Framework
maintenance follows these ownership boundaries.

- `Lakona.Game.Server.Actors` owns the process-local runtime, mailbox,
  `ActorActivationCatalog`, and the narrow `IActorDirectory` port.
- Cluster owns Membership, the distributed Actor Directory adapter, placement
  candidate publication, range transfer and recovery, Startup affinity, and
  private node-to-node RPC.
- Hotfix owns generation validation, publication, dispatch snapshots, service
  providers, retirement, and unload.
- Configuration owns node roles, process budgets, and defaults. Observability
  owns concrete instruments and operational guidance.

The process-local Catalog is the only local activation authority. Framework
startup, placement, remote Host RPC, Hotfix rollback, shutdown, and recovery
all converge on it. Business code never mutates Catalog or Directory state.
`AddLakonaGameServerActors()` installs only this process-local Actor runtime.
`AddLakonaGameServer()` adds Membership, Actor Directory, and cluster routing.
Every Directory acquire or release uses an exact `NodeReference` and
`ActorActivationId`. There is no node-only ownership fallback.

Membership and the Directory locate and fence activations. Application
state stays with the Actor. Local retirement uses the Catalog cell's
exact owner, incarnation, and activation proof before `[ActorStop]`.
It does not consult a possibly newer Directory record to identify the
instance to retire. Exact destroy requests must match the local proof,
and conditional release cannot remove a replacement claim. Directory
failures after local retirement surface with recovery evidence for retry.
A retired activation never reopens.

`IActorRuntime` is a generated-support and advanced local runtime API.
It remains public for generated code, tests, diagnostics, and integrations
that live in application assemblies. It is process-local and
not the recommended daily business API. Framework code with a canonical
`ActorId` may call `LocalExact<TActor>(actorId)` without route lookup or
creation.

### Admission and Shutdown

```mermaid
flowchart LR
    B["ActorAccess.Place(id)"] --> O{"Operation"}
    O -->|"CreateAsync"| C["Require absence"]
    O -->|"EnsureAsync"| E["Return existing or create"]
    O -->|"DestroyAsync"| D["Fence exact current activation"]
    C --> P["Placement and Directory ownership"]
    E --> P
    D --> P
    P --> A["ActorActivationCatalog transaction"]
    A --> M["Start or drain mailbox"]
```

For local and remote Actor calls and posts, the caller owns the distributed-work
admission token until the mailbox accepts the message. Rejection or an
exception before acceptance releases that token on the calling path. The accepting mailbox owns the token
until the turn finishes, including any inline child work. If the mailbox
itself terminates, it releases the tokens of unexecuted entries, fails pending
calls and reports undelivered posts as dead letters.
Returning from `PostAsync`, or canceling or timing out a call's result wait,
does not release an accepted message's token. Shutdown must still wait for
queued and executing work to finish. Cancellation between the initial check
and mailbox admission follows the same pre-acceptance cleanup.

The generated local call path uses the framework Actor runtime's internal
mailbox acceptance tracking. A custom `IActorRuntime` is rejected for calls
when a distributed-work admission gate is supplied. A custom post adapter
must invoke each accepted callback once so it can return the token.

When the Membership Table shows this exact incarnation as Dead and a newer
generation of the same node in the same cluster, the superseded process
retires its local cell and clears that activation's recovery evidence.
It cannot publish, release, resolve or refresh a claim on behalf of the
new process. A replacement discovered during cleanup has the same effect.
A missing row, loss of contact, a closed admission gate or an unconfirmed
directory failure alone supplies no such proof. Normal graceful shutdown
still releases the exact claim.

Expiry of the Membership safety window permanently closes the local
incarnation. During host drain, the Catalog finishes retiring the local
Actor and removes its route cache entry. It starts no further Directory
release or lookup for that incarnation. An unconfirmed claim stays on the
retired cell until local disposal. This gives no assurance of remote release.
Explicit destroy and creation rollback report an unavailable Directory if
the claim cannot be confirmed after expiry. Failures from operations
already in flight are still reported.

Failed-create compensation has a framework-owned 30-second lifetime independent
of caller cancellation, covering retirement and exact claim release. If drain
or release cannot be confirmed within the applicable timeout, the operation
reports both the original creation failure and the compensation failure, and
keeps the fenced Catalog entry available to recovery and a later destroy retry.

At the start of local catalog drain, every mailbox closes to new business
messages, including calls still waiting for space. `TryTell` reports
`ActorUnavailable` for an existing fenced mailbox. Waiting calls fail before
acceptance. A queued message still runs, and an active turn can finish its
inline same-Actor call. A new write to another Actor is subject to the same
fence. The framework keeps its lifecycle path available so the catalog can
retire activations in order and release their exact Directory claims while
cluster transport is available.

Concurrent drain callers share a single attempt. Each caller may cancel its
own wait. The catalog gives each activation a separate cooperative
`DeactivationTimeout` for cleanup and continues with the remaining activations
after a failure. A later explicit drain retries the remaining claims. Final
disposal waits for the current attempt and stops any remaining mailboxes
without rerunning lifecycle hooks.

### Hotfix Dispatch

Generated dispatch retains stable method identity and serialized arguments,
never a Behavior delegate. The executing node resolves the Behavior from the
acquired generation and releases that generation after the turn completes.
This lets an old collectible assembly unload after all of its accepted work
has drained.

Actor work items also carry the originating RPC publication scope across the
mailbox boundary. Notifications published during an awaited `CallAsync` can
therefore join the originating response's delivery barrier. This does not
change mailbox serialization. Posted work and work that outlives the request
cannot extend an already closed response scope.

### Timer Scheduling

The scheduler uses the requested relative delay and its monotonic clock for
the first deadline, with or without timer arguments. UTC due times are for
diagnostics. Correcting the wall clock during registration or between ticks
does not move the scheduled deadline.

The scheduler coalesces heap-change notifications into one pending wake marker.
All registrations remain in the priority queue. A marker requests a fresh check
of that queue, not one callback per notification. A pending marker is consumed
before creating another timed wait. When a timed wait races a wakeup or shutdown,
both wait branches are canceled/drained before another wake reader is started.
Inserting an earlier deadline still interrupts the current wait. Coalescing does
not change due ordering, periodic cadence, dispatch backpressure, or shutdown's
wait for running callbacks.

### Related Architecture Documents

- [Distributed identity and request lifetime](cluster.md#distributed-identity-and-request-lifetime)
- [Cluster RPC composition](cluster.md#cluster-rpc-composition)
- [Actor Directory DHT](cluster.md#actor-directory-dht)
- [Node roles and Actor hosting](configuration.md#node-roles-and-actor-hosting)
- [Hotfix architecture](hotfix/architecture.md)
- [RPC source generation](rpc/source-generation.md)
- [Runtime performance](performance.md)
