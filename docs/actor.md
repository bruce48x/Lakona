# Actors and Hotfix Behavior

A Lakona game Actor is one programming model split across two application
assemblies. Stable `Server.App` owns identity and long-lived mutable state;
reloadable `Server.Hotfix` owns the behavior that reads and changes that state.
Neither half is an independently usable Actor model.

Actors model long-lived mutable game state such as rooms, players, lobbies,
matchmaking queues, leaderboards, and schedulers. An Actor is a concurrency
boundary. It is not an ECS entity, an ORM model, a persistence mechanism, or a
transparent distributed object.

Lakona exposes one public Actor API for game code:
`Lakona.Game.Server.Actors`. The same runtime owns identity, lifecycle,
sequential dispatch, and diagnostics. Its mailbox is an execution mechanism,
not a second Actor API or activation registry.

## Reading Map

| Question | Start here |
| --- | --- |
| How do stable state and reloadable behavior form one Actor? | [Defining An Actor](#defining-an-actor) |
| Which generated selector should business code use? | [Calling Actors](#calling-actors) |
| What happens during one call or timer callback? | [Actor Turns And Hotfix Generations](#actor-turns-and-hotfix-generations) |
| How is an Actor identified? | [Identity And Keys](#identity-and-keys) |
| How is an Actor created or destroyed? | [Lifecycle](#lifecycle) |
| How do fixed replicas and scheduled work behave? | [Startup Actors](#startup-actors) and [Timers](#timers) |
| How do failures and diagnostics surface? | [Failure Model](#failure-model) and [Diagnostics And Privacy](#diagnostics-and-privacy) |
| Where are the distributed and internal algorithms? | [Runtime And Cluster Internals](#runtime-and-cluster-internals) |

## Mental Model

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

`ActorActivationCatalog` owns the exact local activation, lifecycle state,
Actor instance, Directory claim, and mailbox for each `ActorId`. Calls enter
the mailbox and execute the current Hotfix Behavior against the stable Actor
instance. Membership and Actor Directory locate and fence an activation; they
do not store application state.

## Defining An Actor

Hotfix is mandatory for Lakona game servers. User-authored Actor classes in
`Server.App` are stable state holders. Matching Behavior classes in
`Server.Hotfix` contain game decisions.

```csharp
// Server.App
public readonly record struct RoomId(string Value);

[NodeRole("battle")]
public sealed class RoomActor : Actor<RoomId>
{
    internal readonly HashSet<string> Members = new(StringComparer.Ordinal);
}
```

```csharp
// Server.Hotfix
[HotfixBehaviorOf(typeof(RoomActor))]
public sealed partial class RoomBehavior
{
    public ValueTask<JoinRoomReply> JoinAsync(
        RoomActor self,
        JoinRoomRequest request)
    {
        self.Members.Add(request.PlayerId);
        return new ValueTask<JoinRoomReply>(
            new JoinRoomReply { Accepted = true });
    }
}
```

Public ordinary Behavior methods form the remotely callable Actor API by default.
Property and event accessors, lifecycle hooks and timer callbacks are excluded. Use
`[ActorMethod("stable-name")]` to preserve wire identity while a C# method name
changes. Use `[ActorIgnore]` for public composition helpers that must not enter
generation or remote dispatch. The attributes are mutually exclusive, and an
explicit method name must not be empty.

Generated Actor source explicitly enables its nullable context, independently
of the consuming project's nullable setting. Optional module resolution retains
its nullable return annotation; consumers do not need to suppress CS8669 for
framework-generated code.

Generated selectors and the [Hotfix manifest](hotfix/architecture.md#contract-discovery)
use the same Actor method keys and IDs. The loader verifies the key hash before
registering the generated ID.
Array identities preserve their rank and use the element type's assembly; nested
generic identities include all enclosing type arguments, from outermost to
innermost. This applies to both request and result types. The wire serializer
determines which of these types can be sent over the network.

Behavior methods mutate only their target Actor's state. Calls to another
Actor go through generated selectors so routing and placement intent remain
explicit. Actor state must not store transport callbacks, session callback
objects, Behavior instances, Hotfix delegates, or hand-written string
dispatch.

Stable Actor fields and properties should be `internal` unless they are an
intentional public application contract. `Server.App` grants internal
visibility only to its paired `Server.Hotfix` assembly. The Hotfix analyzer
then limits non-public Actor state to the Actor itself and the unique class
whose `[HotfixBehaviorOf]` targets it. Access from a service, lifecycle helper,
or another Actor's Behavior produces `LAKONA20031` as a build error.
Explicitly public members are not restricted by this diagnostic.

Actor classes do not expose activation or deactivation overrides. Initialize
context-independent collections and value state with field initializers. Any
initialization or cleanup that needs the Actor context, application services,
timers, or business rules belongs exclusively in the matching Behavior's
`[ActorStart]` or `[ActorStop]` method. This keeps stable Actors as state
holders and gives each lifecycle phase one user-authored entry point.

Actor request, reply, timer, and lifecycle DTOs are stable protocol contracts,
not Actor state. Remote request and reply DTOs live in non-Hotfix assemblies
and use `[MemoryPackable(GenerateType.VersionTolerant)]` with explicit,
never-reassigned `MemoryPackOrder` values. This permits additive rolling
changes without putting Hotfix types in the serialized graph.

Lifecycle and timer methods also live on the Behavior:

```csharp
[ActorStart]
public ValueTask StartAsync(RoomActor self, ActorStartCall call) => default;

[ActorStop]
public ValueTask StopAsync(RoomActor self, ActorStopCall call) => default;
```

`LAKONA20011` rejects Actor business methods placed in the stable App. Store
long-lived runtime handles in stable Actor state; Hotfix objects must never
keep an old generation alive.

## Calling Actors

Generated APIs expose one injectable `ActorAccess` root:

```csharp
public sealed class ActorAccess
{
    public LocalActor<TActor> Local<TActor>(RoomId id)
        where TActor : Actor<RoomId>;

    public ActorRoute<TActor> Route<TActor>(RoomId id)
        where TActor : Actor<RoomId>;

    public ActorPlacement<TActor, RoomId> Place<TActor>(RoomId id)
        where TActor : Actor<RoomId>;

    public StartupActor<TActor, string> Startup<TActor>(string key)
        where TActor : Actor;
}
```

Use the selector that expresses the caller's intent:

- `Route(id)` is the normal business path. It locates and calls an existing
  logical Actor locally or remotely.
- `Local(id)` bypasses route lookup and calls only the current process. Use it
  only after current-node ownership has already been proven.
- `Place(id)` creates, ensures, or destroys an activation through the
  cluster-aware lifecycle boundary.
- `Startup(key)` calls an Actor group registered by
  `[HotfixConfigureActors]` and preserves affinity for the business key.

Ordinary `Route`, `Local`, calls, posts, and timers never create a missing
Actor. Actor/key mismatches are compile errors because generated overloads bind
each business key type to `Actor<TKey>`.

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
        request,
        cancellationToken);
```

`CallAsync` waits for the Behavior reply and surfaces a typed call failure.
`PostAsync` is acceptance-only: it completes when the target mailbox accepts
ownership of the work. A remote route waits for the receiving node's acceptance
reply, not for the Behavior to finish. Local and remote routes both report
admission failures, including mailbox backpressure, to the caller. Subsequent
Behavior failures belong to execution-side diagnostics; use `CallAsync` when
the caller needs completion or failure, even for a method without a return value.

Game.Server 0.53.32 aligns the local `Route.PostAsync` fast path with this
contract. Rebuild the application's Hotfix assembly to regenerate that path.
Code that relied on local Route posts finishing the Behavior before returning,
or catching its exception, must use `CallAsync`. Self-posts are queued for a
later turn rather than executed inline. Cancellation before acceptance can
prevent admission; after acceptance it cannot withdraw the queued work. A
remote timeout or cancellation before the acceptance reply arrives may leave
the outcome unknown, so it is not evidence that retrying cannot duplicate work.

Within a turn, await each call to the same Actor before starting another.
An inline call may itself await a nested call. Two unfinished calls from the
same parent would mutate one instance concurrently, so the second fails with
`InvalidOperationException` before acceptance. Replace parallel self-calls
with sequential awaits. Use `PostAsync` to schedule a later turn when no
immediate result is needed. The mailbox waits for any started inline child
to finish even if its parent returns or throws early.

For local and remote Actor calls and posts, the caller owns the distributed-work
admission token until the mailbox accepts the message. Rejection or an exception before acceptance
releases that token on the calling path. The accepting mailbox owns the token
until the turn finishes, including any inline child work. If the mailbox
itself terminates, it releases the tokens of unexecuted entries, fails pending
calls and reports undelivered posts as dead letters.
Returning from `PostAsync`, or canceling or timing out a call's result wait,
does not release an accepted message's token: shutdown must still wait for
queued and executing work to finish. Cancellation between the initial check
and mailbox admission follows the same pre-acceptance cleanup.
The generated local call path uses the framework Actor runtime's internal
mailbox acceptance tracking. A custom `IActorRuntime` is rejected for calls
when a distributed-work admission gate is supplied. A custom post adapter
must invoke each accepted callback once so it can return the token.

Local acceptance-only posts start a new wait-dependency chain when their turn
runs. A sender that has finished its turn can therefore receive a call back
from the posted work, including after multiple posts or a self-post. The
originating trace context is retained independently. Calls that wait for a
reply still propagate the wait chain and reject a circular dependency such
as A waiting for B while B calls A. Business code must not keep the sender's
turn waiting for posted work through a separate completion signal: that
application-defined dependency is outside the runtime's call-chain tracking.

The method selector must be a direct static lambda in the form
`static behavior => behavior.MethodAsync`. This keeps Go to Definition pointed
at the implementation and binds method identity without retaining an old
Hotfix generation. The calling node does not construct the Behavior; only the
node executing the Actor resolves its application dependencies.

Inside one Actor turn, code may call methods on `self` directly. Across Actor
boundaries, use `ActorAccess`. `IActorRuntime` is a generated-support and advanced local runtime API.
It remains public because generated code, tests,
diagnostics, and framework integrations may live in user assemblies, but it is
process-local and not the recommended daily business API. Framework code that
already holds a canonical `ActorId` may use generated
`LocalExact<TActor>(actorId)`; this performs neither route lookup nor creation.

Local `IActorRuntime.AskAsync<TActor, TResult>` and remote reply conversion
accept a successful `null` reply for reference types and `Nullable<T>`.
Non-null replies must match the requested type; `null` cannot represent a
non-nullable value type. Nullable reference annotations (`string` versus
`string?`) are compile-time checks, not distinct runtime reply types.
Handler failures and cancellation remain failures, not successful null replies.

## Actor Turns And Hotfix Generations

One accepted call, post, lifecycle hook, or timer callback executes as one
serialized mailbox turn. When execution begins, the runtime acquires one
Hotfix dispatch snapshot and uses it for the whole turn. Publishing a newer
generation affects later turns; it cannot switch Behavior midway through an
in-flight turn.

This rule applies equally to local and remote posts. Remote admission validates
the method and decodes the stable request DTO without keeping that generation
leased for the queue's lifetime. A method removed before execution fails through
the mailbox's normal failure path; the runtime does not fall back to an old
generation. Post acceptance still acknowledges enqueueing, not business success.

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

Caller cancellation and timeout stop waiting for a result. Before mailbox
admission, cancellation can prevent admission; after admission, queued and
running work continues. Behavior methods accept only the Actor and request DTO,
with no caller `CancellationToken`. Cancellation does not roll back side effects
or prove that work stopped. Model cancellable business operations explicitly,
for example with an operation id and a separate cancellation command. Framework
lifecycle and timer cancellation remain independent of ordinary calls.

Local cycle detection follows live waits. A post starts an independent chain,
and a caller that timed out or canceled its wait no longer blocks a later
callback. An inner caller still waiting for a reply remains in the chain.
Diagnostics keep the original causal path. A synchronous destroy that would
wait on its own turn is rejected before closing admission or stopping timers.
Use `RequestDeactivation` for voluntary self-deactivation. A queue timeout
reports one failure to the sender without publishing a second fault to a
response task for work that was never accepted.

## Identity And Keys

The Actor base type declares its business key:

```csharp
public sealed class RoomActor : Actor<RoomId>
{
}
```

Supported keys are `string`, `bool`, `char`, the signed and unsigned 8-, 16-,
32-, and 64-bit integer types, `Guid`, and enum values with nonnegative numeric
values. A wrapper may expose a public readable, non-indexed `Value` property
of one of these types; its value must not be null. Other key types are rejected.
Formatting is culture-independent, and the formatted key is URI-escaped in
the canonical identity:

```text
<actor-name>/<escaped-key-value>
```

`ActorContext.Id` is the complete type-qualified runtime identity.
`ActorContext.Key` is the decoded business-key portion. Behavior that needs a
room, user, queue, or zone key uses `Key`; it must not strip the Actor-name
prefix from `Id` itself.

`ActorContext.ActivationId` identifies this particular in-memory activation.
Behavior can read `self.Context.ActivationId` from `[ActorStart]` onward,
including ordinary calls, timers, and `[ActorStop]`. It is available for both
local-only and distributed Actors. For distributed Actors it matches the
Directory record's `ActivationId`.

The value stays unchanged across Hotfix reloads and idempotent `EnsureAsync`
calls. Destroying and recreating an Actor produces a new value even when its
`ActorContext.Id` stays the same. Use it to distinguish instance lifetimes, for
example when recognizing callbacks from an older activation. It is a random
identity, not an ordered version or a persistent business id; external storage
must enforce any conditional writes that use it. A context created directly
with the public constructor has the default activation id until replaced by
the framework-assigned context during hosting.

Use `[ActorName]` to pin a long-lived Actor wire name and `[ActorMethod]` to pin
a method wire name. Actor, request, and result type identities remain part of
the generated method id.

Actor ids are global business ids. They must not encode a node id, endpoint,
connection id, callback state, or RPC session. Useful identities look like:

```text
user/player-123
matchmaking/default
room/room-456
leaderboard/current
```

## Lifecycle

Lifecycle has one business facade and one local transaction owner:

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

- `CreateAsync()` is strict across the cluster and fails if the logical Actor
  already has an activation or another caller wins ownership.
- `EnsureAsync()` is idempotent. It returns the existing activation or creates
  one when absent.
- `DestroyAsync()` is idempotent when absent. It captures and retires only the
  exact activation found by the operation; a delayed request cannot destroy a
  replacement.

### Initialization input

`Place<TActor>(key).EnsureAsync(arguments, cancellationToken)` supplies a detached
MemoryPack snapshot to a new activation's `[ActorStart]` hook. Argument validation
and startup execution use the same Hotfix dispatch snapshot. A missing or incompatible
hook fails the activation; publishing a newer generation after startup succeeds
does not invalidate that completed initialization. Declare that hook
with `ActorStartCall<TArgs>` and use `TryGetArguments(out var args)` to distinguish
an initialization snapshot from a parameterless activation:

```csharp
await actors.Place<PlayerActor>(playerId).EnsureAsync(initialSnapshot, cancellationToken);

[ActorStart]
public async ValueTask StartAsync(PlayerActor self, ActorStartCall<PlayerSnapshot> call)
{
    self.Data = call.TryGetArguments(out var snapshot)
        ? snapshot
        : await _store.LoadAsync(self.Context.Key, call.CancellationToken);
}
```

The example's Actor, DTO, and store are application-defined. Input must be a
concrete non-generic MemoryPack DTO in a stable assembly, using the version-tolerant
DTO conventions above. Serialized input is limited to one MiB, additionally subject
to transport limits. Local activation also deserializes the snapshot; it does not
share the caller's mutable object. A new activation rejects a mismatched contract
or an untyped/missing Start hook instead of dropping the input. Parameterless
`EnsureAsync(ct)` and existing `ActorStartCall` hooks remain supported.

An existing active Actor is reused without applying new input. Ensures that join
the same in-flight startup task on the owner await its result; only the request
that starts that attempt chooses its input. A parameterless request can win too.
Concurrency at the caller does not guarantee that requests join the same attempt.
Ensure success means the
activation became ready, not that this caller's input was applied. Directory
ownership alone is insufficient: clustered Ensure confirms readiness at the exact
owner/activation. This can add a remote round trip and make parameterless concurrent
Ensure wait longer than earlier releases.

Startup failure completes waiters on that attempt with failure and uses normal
failed-create compensation. Those waiters do not automatically retry. Once cleanup
finishes, a request that previously observed no Directory entry but reaches the owner
late can start a new activation with its own input, even if it was issued concurrently
with the failed request. An explicit retry can also start a new attempt. This can
execute ActorStart again for the same Actor ID on a new instance after the failed
instance is removed; it does not reinitialize a successfully running instance.
ActorStart external side effects should therefore tolerate retries across activation
attempts. Cancelling a follower stops its wait,
not shared startup. The initiating operation retains existing cancellation and drain
semantics. Cleanup cannot roll back a committed application database transaction or
other external side effects. Inputs are not stored in Directory or replayed on future
activations; applications must not resubmit stale initial snapshots after an Actor
has progressed and retired.

#### Contract diagnostics and nested data

From Game.Server 0.53.14, `LAKONA20064` is a compile error on `[ActorStart]`
parameters whose `ActorStartCall<TArgs>` root violates a statically known rule:
the root must be a concrete, non-generic class (including its containing types),
carry `[MemoryPackable]`, and belong outside Hotfix. The analyzer recognizes the
current project's `LakonaProjectRole` and referenced assemblies' role metadata.
It reports the type, assembly, violated constraints and repair hints. Keep the
Game.Server compiler extension enabled in Hotfix projects. Runtime scanning and
serialization retain validation, including collectible load contexts, which
cannot generally be determined at compile time. An unmarked referenced assembly
is not proof that its eventual runtime load context is stable.

The root marker does not make its entire object graph serializable. For example,
put these contracts in App or a stable shared contract project:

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
external member may need `[MemoryPackAllowSerialize]`; that attribute suppresses
the generator diagnostic, but does not install a formatter. Register provider
formatters before serialization on callers and before deserialization on owners.
Keep contracts, formatter implementations and registrations in stable assemblies;
do not put collectible Hotfix types in process-wide formatter caches. The root
still requires `[MemoryPackable]`; wrapping an external value in a stable root DTO
does not remove its member serialization obligations. See the upstream
[MemoryPack formatter documentation](https://github.com/Cysharp/MemoryPack#customformatter).

Executable examples: [nested DTOs](../tests/Lakona.Game.Testing.Fixtures.App/CounterActor.cs),
[custom member formatter](../tests/Lakona.Game.Testing.Fixtures.App/CounterExternalId.cs),
and [local/cross-node activation tests](../tests/Lakona.Game.Testing.Tests/ActorClusterLifecycleTests.cs).
These tests use real Ensure and Actor calls, verify detached nested data and
formatter output, reuse an active Actor, and cover failed startup and retry.
For the full artifact-loading host path, see
[public host integration testing](contributing/testing.md#full-application-host-tests).

Deploy Game.Server 0.53.12 or newer on participating nodes before using this feature.
Argument-bearing activation and readiness confirmation use a new cluster RPC method;
older nodes reject it rather than silently treating it as parameterless creation.
This is not a guarantee of mixed-version operation.

Create and Ensure carry the Hotfix version that minted the lifecycle
capability. The selected owner rejects an obsolete generation before creating
state. Destroy remains valid across a Hotfix reload when its exact activation
proof still matches, so replacing Behavior cannot strand an activation that
must be released.

An Actor that owns the decision that its business lifetime has ended calls
`Context.RequestDeactivation()`. The request is valid only during an active
turn, is discarded if that turn fails, and closes new admission after a
successful reply before scheduling normal destruction. External coordinators
use `Place(id).DestroyAsync()`.

Creation attaches the stable Actor to its runtime context, then opens admission
only after Directory ownership and `[ActorStart]` succeed. Destruction closes
admission first, drains already accepted work, runs `[ActorStop]`, conditionally
releases the exact Directory claim, and then removes the activation. Calls
racing with stop are rejected; they cannot queue behind deactivation and reopen
the Actor. Stop-hook exceptions are reported while cleanup continues.

Failed creation follows the same drain, exact claim release, and removal order,
without running `[ActorStop]`. A cancelled or timed-out start wait does not
prove that `[ActorStart]` has finished; its claim must remain held until that
accepted work finishes.

If drain or exact claim release cannot be confirmed, admission remains closed
and the fenced claim remains recoverable for a later destroy retry. Lifecycle
state never moves backward, and a retired Actor is never reopened.

The mailbox records completion of `[ActorStop]` for each activation. A retry
waits behind a running hook and skips a hook that already finished, even if
the first caller timed out or cancelled its wait. A hook skipped before entry
or interrupted by cooperative cancellation may run on retry. Make external
effects idempotent across interrupted attempts and process restarts.

Local retirement uses the Catalog cell's exact owner/incarnation/activation
proof, rather than looking up a possibly newer Directory record before running
`[ActorStop]`. Exact destroy requests are checked against that local proof;
conditional release cannot remove a replacement claim. Directory failures still
surface after local retirement and keep its recovery evidence for a retry.

`[ActorLocalOnly]` Actors skip Directory and route-cache work. Process-local
composition supports `Local` and local placement; `Route` requires clustered
composition and fails when Actor Directory is absent.

Business placement errors surface as `ActorPlacementException`. Framework
integration may receive typed `ActorHostingException` cases for duplicate
hosting, type mismatch, remote ownership, Directory unavailability, or stop
failure. These are activation failures, not call failures.

## Startup Actors

Startup Actors are explicitly deployed, strongly stateful Actor groups. Each
capable node hosts one physical replica, while `.Startup(key)` binds a business
key to one exact replica. They are not stateless workers, ordinary
load-balanced calls, or virtual Actors.

The Actor's `[NodeRole]` and the node's `Lakona:Node:Roles` determine capable
hosts. Register a group from the Hotfix assembly's single optional startup
root:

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

The parameterless registration uses rendezvous hashing for the first owner.
Pass a selector to `RegisterStartup<TActor, TKey>(selector)` when the product
needs another initial placement policy. Policy changes affect only keys without
an existing affinity unless the product performs an explicit migration.

Startup affinity guarantees at most one live owner for each Actor type and
business key. Node joins, load changes, candidate ordering, selector changes,
and Hotfix publication do not move an existing key while its exact owner
incarnation remains live. An unreachable or indeterminate owner is not treated
as dead; ambiguity fails closed. Only Membership committing that incarnation
out permits selection of a replacement.

A pending affinity reserves the original target and generation for recovery.
Delivery waits for the exact replica to confirm retention. If its reply is
lost, the next call can retry retention for that generation. A delayed reply
cannot move the key back after failover. A withdrawn or incompatible
descriptor pauses calls while the owner stays in Membership. After rollback
the same owner can serve the key again. Calls resolve the existing replica
activation. Only replica creation may acquire a missing directory claim.

Hotfix publication replaces Behavior on the existing replica without changing
its affinity identity. An incompatible Behavior change requires explicit state
migration or unavailability; it must not create a parallel owner. Failover
preserves single ownership but does not preserve process-memory Actor state.

The framework advertises a replica only after `[ActorStart]` succeeds and
withdraws it before removal. Detailed affinity partitioning, recovery, and
Membership transitions belong to
[Sticky Actor Placement](cluster.md#sticky-actor-placement).

## Timers

Create Actor-owned timers inside the owner's active turn and select a method on
its Behavior directly:

```csharp
self.TimerId = self.CreatePeriodicTimer(
    static (RoomBehavior behavior) => behavior.OnTimerAsync,
    TimeSpan.Zero,
    TimeSpan.FromSeconds(1));

[ActorTimer]
private ValueTask OnTimerAsync(
    RoomActor self,
    TimerTick tick)
{
    return default;
}
```

`CreateOnceTimer` omits the period. Both creation methods register
synchronously and return `TimerId`; store the id in stable Actor state only
when early cancellation is needed. `DestroyTimer` is synchronous and prevents
future delivery without waiting for a callback already running.

An `[ActorTimer]` method returns `ValueTask`, accepts
`(ActorType, TimerTick<TArgs>)` or `(ActorType, TimerTick)`, and is excluded from Actor RPC even when
public. It cannot also declare `[ActorMethod]`, `[ActorIgnore]`, `[ActorStart]`,
or `[ActorStop]`. Registrations retain serialized arguments and method
identity, never a Hotfix delegate. The callback acquires the current generation
when its mailbox turn begins.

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

Timer callbacks follow their owning Actor's `NodeRole`, using the same local
role filter as ordinary methods and lifecycle hooks. Initial load and reload
exclude non-local callbacks before Behavior activation and dependency checks;
local Behaviors still require all their component dependencies to be enabled.

Use the overload without arguments when the callback only needs Actor state.
`TimerTick` exposes `TimerId` for cancellation. These registrations carry no
business payload and skip argument serialization and reconstruction. Existing
`TArgs` overloads remain supported: pass the argument after the timing values
and declare `TimerTick<TArgs>` to receive a creation-time snapshot. Each periodic
tick reconstructs that snapshot; changes to `tick.Args` do not carry forward.
Keep evolving state on the Actor. Both forms retain the same activation ownership,
mailbox ordering, cancellation and current-generation dispatch semantics.

When migrating an existing callback from `TimerTick<TArgs>` to `TimerTick`,
cancel and recreate its timers, or restart the owning activation during rollout.
The argument type participates in the method identity, so a Hotfix reload alone
does not redirect registrations made against the old signature. Keeping existing
generic callbacks requires no migration.

Timer argument declarations are checked during compilation (`LAKONA20055`
and `LAKONA20056`) and again against the candidate's actual load context before
publication. Argument types, including array elements and generic arguments,
must come from stable assemblies such as `Server.App`. Hotfix-private
dependencies cannot own these types either.

The root argument cannot be generic except for nullable supported scalar values;
wrap a collection in a stable named DTO. Supported data consists of scalar
values (including enums, `Guid`, dates, and `TimeSpan`), single-dimensional
zero-based arrays, nested `List<T>` values, and concrete DTO classes using public
properties. Public fields, `object`, interfaces, delegates, abstract types,
custom structs, and unsupported framework types are rejected, including when
nested in DTO properties. Declared type traversal is bounded to 32 levels;
self-referential DTO declarations remain valid. Validation does not execute
DTO constructors or getters. Actual reference cycles, excessive payload depth,
and changes to serialized properties during reconstruction are rejected by the
registration-time round-trip check. The original value graph is encoded once;
the resulting JSON is compared with the reconstructed value's JSON, not with
object equality. DTO getters must expose data without side effects.

Timer arguments do not support polymorphic values. Each non-null DTO, array,
and list must have exactly its declared type, including nested
properties and collection elements. Nullable scalars remain supported. A
mismatch fails registration with the value path and both types instead of
silently dropping derived properties. `sealed record` and `sealed class` are
recommended, not required; inherited DTO declarations work when the argument
is declared as its actual concrete type.

Starting with Game.Server 0.49.26, callers passing a derived instance through a
base declaration must use the concrete DTO type in the callback and creation
call, or copy the intended data into the declared DTO. Apply the same rule to
nested properties and collection element types. Existing non-polymorphic DTOs
and the JSON payload format remain compatible.

A timer belongs to one exact activation. Stopping that activation cancels
future callbacks, and a pending tick cannot reach a replacement with the same
key. Creation and cancellation require the owner's active turn and Hotfix
scope. Missing or completed timers are ignored; canceling a timer owned by
another activation is rejected.

An asynchronous callback can create or cancel timers after an `await`.
Its Hotfix scope remains active until the returned `ValueTask` completes,
faults, or is canceled.

The scheduler uses the requested relative delay and its monotonic clock for
the first deadline, with or without timer arguments. UTC due times are for
diagnostics. Correcting the wall clock during registration or between ticks
does not move the scheduled deadline.

Each timer has at most one pending or running callback. For a periodic timer,
the next due time is `max(actualStart + period, completion)` using a monotonic
clock. Slow callbacks do not build a historical backlog. Queue pressure delays
accepted callbacks rather than silently dropping them. Callback failures are
reported without retrying that execution; periodic timers continue with their
next round, while one-shot timers end.

The scheduler coalesces heap-change notifications into one pending wake marker.
All registrations remain in the priority queue; a marker requests a fresh check
of that queue, not one callback per notification. A pending marker is consumed
before creating another timed wait. When a timed wait races a wakeup or shutdown,
both wait branches are canceled/drained before another wake reader is started.
Inserting an earlier deadline still interrupts the current wait. Coalescing does
not change due ordering, periodic cadence, dispatch backpressure, or shutdown's
wait for running callbacks.

Timers are process-memory resources and do not provide exactly-once business
side effects. Process loss requires application recovery or a durable
scheduler. The process-wide capacity and diagnostics are defined in
[Timer Configuration](configuration.md#timers) and
[Observability](observability.md#instrumentation-scopes).

## Failure Model

Generated `CallAsync` operations return the Behavior reply on success and
throw `ActorCallException` with a structured `ActorCallStatus` on failure:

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

Automatic retry is permitted only when local or remote evidence proves the
Behavior did not enter its mailbox. A stale exact route may be invalidated,
resolved again, and retried once under that proof. Timeout, disconnect,
cancellation, and any other failure after possible execution are indeterminate
and are not retried automatically. A rejection belongs to a single dispatch.
When an accepted turn observes a downstream actor missing, the caller still
receives the failure, but the outer operation cannot be retried on that
evidence. This also applies to reentrant calls and local Startup Actor selection.

Missing Actor behavior is deterministic: calls return or throw
`ActorNotFound`, and timers never resolve or recreate an Actor by id.

## Diagnostics And Privacy

Default Actor diagnostics expose aggregate Actor-type and mailbox counts, not
per-Actor identity or request state. Metrics and default diagnostic JSON must
not include Actor ids, message payloads, request values, session ids, tokens,
or user identifiers. Metric collection reads maintained aggregate counters; it
must not enumerate every live mailbox during a scrape.

Low-cardinality fields may include Actor type, message type, timeout reason,
queue totals, and processed, rejected, or slow-message counts.

Concrete meters, activities, tags, dashboards, and alert guidance belong to
[Observability](observability.md).

## Runtime And Cluster Internals

The programming model above is authoritative for game code. Framework
maintenance follows these ownership boundaries:

- `Lakona.Game.Server.Actors` owns the process-local runtime, mailbox,
  `ActorActivationCatalog`, and the narrow `IActorDirectory` port.
- Cluster owns Membership, the distributed Actor Directory adapter, placement
  candidate publication, range transfer and recovery, Startup affinity, and
  private node-to-node RPC.
- Hotfix owns generation validation, publication, dispatch snapshots, service
  providers, retirement, and unload.
- Configuration owns node roles, process budgets, and defaults; Observability
  owns concrete instruments and operational guidance.

The process-local Catalog is the only local activation authority. Framework
startup, placement, remote Host RPC, Hotfix rollback, shutdown, and recovery
all converge on it; business code never mutates Catalog or Directory state.
`AddLakonaGameServerActors()` installs only this process-local Actor runtime;
`AddLakonaGameServer()` adds Membership, Actor Directory, and cluster routing.
Every Directory acquire or release uses an exact `NodeReference` and
`ActorActivationId`; there is no node-only ownership fallback.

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

Continue with the owning authority for deeper mechanics:

- [Distributed identity and request lifetime](cluster.md#distributed-identity-and-request-lifetime)
- [Cluster RPC composition](cluster.md#cluster-rpc-composition)
- [Actor Directory DHT](cluster.md#actor-directory-dht)
- [Node roles and Actor hosting](configuration.md#node-roles-and-actor-hosting)
- [Hotfix architecture](hotfix/architecture.md)
- [RPC source generation](rpc/source-generation.md)
- [Runtime performance](performance.md)
