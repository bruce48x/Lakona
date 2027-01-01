# Hotfix Components

A `[HotfixComponent]` groups operations that services, Actors, or other
components on one node can share. For example, an update to leaderboard
queries can replace the store's C# methods while keeping its existing
Redis connection.

The component object lives in `Server.Hotfix` for one generation.
Stable resources live in the root service provider or in a
`[ComponentState]` class in `Server.App`. A stateless component needs
no State class. Lakona never generates one implicitly.

## Choose the Owner

| Need | Where it belongs |
| --- | --- |
| Reusable logic with no retained data | A concrete component injected into its consumers |
| A stable client or pool constructed synchronously | A root singleton registered by [ComponentConfigureServices](#stable-service-registration) or App `AddServices` |
| A connection established asynchronously or a snapshot loaded at startup | A component initializes it in Start and transfers it to its State |
| Mutable player or room state that requires serialized execution | An [Actor](../actor.md#execution-model) with a mailbox |
| Recurring work | An [Actor timer](../actor.md#timers) that awaits the component call |

One node can run many callers concurrently, including callers on two
generations sharing the same State. Components provide no mailbox,
mutual exclusion, or thread-safety guarantee. Use immutable snapshots
or stable synchronization when sharing data.

## Declaration

The following example loads a complete region snapshot on data nodes.
The App owns the stable types. The Hotfix component owns loading and
lookup. The application supplies `RegionConfig`, `LoadRegionsAsync`, and
the `NpgsqlDataSource` registration.

```csharp
// Server.App, with LakonaProjectRole=ServerApp
[ComponentState]
public sealed class RegionState
{
    internal IReadOnlyDictionary<int, RegionConfig> Regions =
        new Dictionary<int, RegionConfig>();
}

// Server.Hotfix, with LakonaProjectRole=Hotfix
[HotfixComponent]
[NodeRole("data")]
public sealed class RegionConfigUtil(RegionState state, NpgsqlDataSource dataSource)
{
    [ComponentStart]
    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        // Load with finite awaited I/O, then publish a complete stable snapshot.
        state.Regions = await LoadRegionsAsync(dataSource, cancellationToken);
    }

    public RegionConfig Get(int id) => state.Regions[id];
    // LoadRegionsAsync and the stable RegionConfig DTO are application-defined.
}
```

### Component and Constructor Rules

Components are public, sealed, top-level, non-generic classes with
exactly one public constructor. Inject dependencies directly and keep
dependency fields private and readonly. An optional `[NodeRole]` selects
which nodes register and construct the component. Omit it to run on
every node. Depending on a component excluded by local roles fails
validation. It cannot enable that component.

Components are injected by concrete type only, including from Behavior, RPC
and HTTP services. Component interfaces/base aliases, collections, keyed or
optional injection, factories, overrides and service locators are unsupported.
The generated concrete singleton registration is authoritative. Stable
infrastructure dependencies such as `ILogger<T>`, `IConfiguration` or a root
database pool still use normal DI. Opaque infrastructure factories cannot hide
component lifecycle dependencies.

| Constructor dependency | Rule |
| --- | --- |
| Another component | Inject its concrete type. Constructor dependencies must form an acyclic graph. |
| Custom ServerApp type | Inject at most one concrete marked State. Even read-only access or a method call requires this declaration. |
| Framework, generated, or external infrastructure | `ActorAccess`, `ILogger<T>`, `IConfiguration`, `HttpClient`, database clients, and ordinary resource wrappers remain valid. |

App interfaces, values, arrays, nested generic wrappers, manual singleton
registration, `object`, and `dynamic` cannot hide custom App dependencies.
Keep business APIs in the component and stable data or handles in its
single State. Marking a business class as State is insufficient. App
DTOs remain valid as method arguments and local values.

### Stable State

Declare State as a public, sealed, top-level, non-generic `Server.App`
class with a public parameterless constructor. Constructors may only
initialize basic structures. State can hold fields and auto-properties.
Ordinary methods, computed properties, indexers, and operators are
forbidden, including inherited business members.

Only actual `IDisposable.Dispose` and `IAsyncDisposable.DisposeAsync`
implementations may perform mechanical release, explicitly or implicitly.
A method named `Dispose` is insufficient. Keep release inline and move
helpers and business logic into the component.

The framework discovers State through `LakonaProjectRole` assembly
metadata and registers each concrete type once in root DI. Surrounding
whitespace is ignored. `ServerApp` and `Hotfix` compare case-insensitively
in generation and diagnostics. Directory and assembly names do not
determine the role. Never override the registration, construct a State
manually, or shadow it in generation DI.

### State Injection and Storage

Each injected State has one component owner. Consumers inject the owner.
The paired App can grant internal access to Hotfix with `InternalsVisibleTo`.
The analyzer enforces this ownership contract within a trusted application.

State injection uses a required, unkeyed, by-value parameter of its concrete
marked type. Arrays, collections, factories, `Lazy` and other nested generic
wrappers containing State are unsupported, including for non-component
consumers. Ordinary stable resource interfaces and wrappers remain supported.
`ILogger<State>` is a logging category, so it does not count as State injection.
Retain State in at most one private readonly field or private get-only auto-property,
using that same concrete State type. A captured primary-constructor parameter
also counts as storage. Use it directly, or initialize one member and use
that member thereafter. Do not retain both or erase State to object/interface storage.
Private computed views add no storage. These violations use `LAKONA20061`.
Runtime composition also rejects wrapped injection, duplicate stored State fields
(including compiler-generated fields) and multiple component owners before Start.

State declaration violations use `LAKONA20062`. Both compiler and runtime reject
unsupported dependencies and executable State members. These checks cover declarations.
They cannot inspect every method body or object graph. Resource objects
must not hide Hotfix logic or State references.

### Lifecycle Hooks

Start and Stop are independent and optional. The attributes identify each
method. Each may occur at most once and a method cannot carry both.

```csharp
[ComponentStart]
public ValueTask StartAsync(CancellationToken cancellationToken) => default;

[ComponentStop]
public ValueTask StopAsync(CancellationToken cancellationToken) => default;
```

The signature is exactly a public instance non-generic method returning
`ValueTask`, with one mandatory by-value `CancellationToken`. `Task`, generic
returns, optional tokens, `ref`, `in`, `out`, and context wrappers are unsupported.
Omit unused hooks instead of adding empty methods.

## Stable Service Registration

Use `[ComponentConfigureServices]` on the Hotfix component to register a
stable resource once at host build. App State cannot declare this hook.
A component that only registers a resource needs no State.

```csharp
// Server.Hotfix
[HotfixComponent]
[NodeRole("data")]
public sealed class PostgresUserStore(NpgsqlDataSource dataSource)
{
    [ComponentConfigureServices]
    public static void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("AgarGamePostgres")
            ?? throw new InvalidOperationException("PostgreSQL configuration is required.");
        services.TryAddSingleton(_ => NpgsqlDataSource.Create(connectionString));
    }
}
```

The signature is exactly public static non-generic `void(IServiceCollection,
IConfiguration)`, with two mandatory by-value parameters, no `async`, and at
most one marked method per component. Names are not binding. State itself remains
framework-registered. The hook cannot register or replace any marked State or component.
The host checks [the full contract](architecture.md#contract-discovery) before
calling the first registration method. A missing RPC implementation, invalid
lifecycle signature, conflicting State owner or local component cycle fails
`BuildAsync` before any component can register a root factory.

### Ordering and Allowed Registrations

`NodeRole` filtering applies before registration and activation. A
data-only component therefore requires no connection string on a gateway
or battle node that lacks the data role.

Methods execute once per host Build, after App `AddServices`, in ordinal component
full-name order. They only register services and validate configuration, without
constructing components, resolving services, building a temporary provider or doing
I/O. They cannot rely on another registration method having run. Normal DI
registration ordering and `TryAdd` semantics apply. There is no registration
dependency graph or priority API.

This entry accepts unkeyed singleton registrations of closed stable service and
implementation types, using `AddSingleton<TService, TImplementation>` or a factory.
Instances, scoped/transient registrations and open generics are unsupported here.
The root must be able to resolve every factory dependency without Hotfix logic or
ComponentStart. Keep full host composition in App `AddServices` when needed.
Keep resource libraries in App's deployment dependency closure so their types
are shared by every Hotfix load context.

### Factory Ownership

Factory registrations are materialized through root DI immediately after Build,
before their Hotfix delegates are cleared. A single last registration resolves
directly without touching earlier App services or an explicit `IEnumerable<T>`.
Earlier factories hidden by later registrations require DI's default collection,
with only component factories or existing instances for that service. Build rejects
ambiguous combinations before activating unrelated services. Use distinct service
types or compose such groups in App `AddServices` instead.

DI owns successfully transferred resources and disposes them even if startup
later fails. No second provider or resource cache is introduced. Factories must
supply their own resources for transfer, never borrowed services. Keep partial
work inside the factory until success and clean it up if the factory throws.
The framework rejects obvious invalid results including direct Hotfix Types,
assemblies and members. It disposes rejected resources before reporting the
validation error, preserving any cleanup failure. The injected provider belongs
to the host and is never disposed by this check. Returned objects must retain no
Hotfix objects, callbacks, Types or metadata, including through nested references.
The framework does not scan arbitrary third-party object graphs.

The singleton lives through all Hotfix generations. Root DI disposes it
after component Stop and generation cleanup. The host preserves the
initial assembly and bindings until `HotfixManager` takes them at
startup. Moving a version pointer cannot change the prepared assembly.
A host disposed without Start unloads it too.

Validation and reload check the hook declaration without repeating
registration. Editing root registration code requires a restart.
Changing stable types requires rebuilding App and Hotfix together.
For one singleton per generation, use `[HotfixConfigureServices]`.

## Startup

Hotfix DLLs identify component types and their hooks in the
[contract manifest](architecture.md#contract-discovery). The host still checks
the loaded declarations, dependency graph and effective node roles before
activation.

Start dependencies before consumers. The framework processes them
serially, using deterministic full-name ordering for unrelated components.
Even components with no hooks participate in the activation record.
Constructors only assemble dependencies. They must do no I/O, mutate no
State, and use no data that depends on Start. Every parameter must resolve
before Start. For an asynchronous client, inject the stable owner that
will acquire it.

### Initializing a Resource

Keep a new resource local while connecting or probing. Await completion
and transfer it into State only on success. If any step fails, dispose
the candidate. Use finite client timeouts. Abandoning creation with
`WaitAsync(token)` can leave a successful late result without an owner.

### Startup Failure

Initial component Start completes inside candidate activation before Startup
Actors, RPC/listener admission and Ready publication. Metadata validation runs
without Start. A failed initial Start keeps the node NotReady and stops only
successfully activated components, in reverse order, using an independent
shutdown token. The failing component owns cleanup of its partially created
resources. The framework preserves the original error, reports cleanup failures
and continues other stops. There is no automatic retry or forced termination.
Restart after failed initialization. A cancellation request does not prove
that an operation has finished.

## Reload and Stable State

Each generation gets new singleton component objects. Ordinary constructor
injection supplies the same root State objects. A normal reload runs neither
Start nor Stop. V1 can perform Start and V3 the final Stop, so lifecycle data
must not be kept in component instance fields.

The first published generation freezes the effective component set, including
stateless helpers. Identity is `Type.FullName`, with no extra ID or alias.
Adding, removing or renaming a component requires restart. Candidates cannot
change State binding or introduce a dependency inconsistent with the recorded
activation order. Rejection leaves the previous generation published. Changing
Start code does not apply new initialization to an already activated node.

State can contain stable DTOs, collections, synchronization primitives and
stable external resource handles. It must not retain Hotfix objects, delegates,
callbacks, event subscriptions, tasks, providers or reflection metadata from a
collectible generation, including through containers or `object`. State type
layout and stable dependencies require an App rebuild and node restart.
Overlapping generations must agree on the meaning of the shared data.

Never expose the State object or a mutable collection it owns. An
`IReadOnlyDictionary` view alone cannot protect a mutable backing
dictionary. Diagnostics check declaration, ownership, registration,
and direct access. There is no general heap scanner or State migration
system.

## Shutdown and Resource Ownership

Standard shutdown freezes publication and closes managed ingress using the
existing node admission and Actor mechanisms. ActorStop runs before component
Stop. The latest component implementation performs Stop in reverse **recorded**
activation order, after existing generation leases (including older generations
sharing State) finish. Provider cleanup and load-context retirement then proceed.
Root DI performs final stable resource disposal last.

Components do not intercept ordinary methods or count arbitrary direct calls.
Owners of custom callers must stop those sources and await completion before
component shutdown. A shutdown token does not justify disposing resources still
in use. The framework waits for existing execution to finish, so code that
ignores shutdown can delay process exit. Stop failures do not skip other Stop
hooks or provider cleanup.

State may implement `IDisposable` or `IAsyncDisposable` for mechanical
release. Root DI owns that final disposal. Stop can close a resource
gracefully, but must not duplicate final disposal. Never register a second
DI owner for a State-owned resource.

## Background Work

Components cannot own detached tasks, recurring loops, timers, long-lived
callbacks, or event subscriptions into Hotfix. Await finite I/O inside
the managed call. To schedule work, use an Actor Behavior and `ActorTimer`.
The timer callback may await a component method in its execution scope.
Adding Start and Stop hooks provides no background worker.

## Agar Example

The runnable example is [Game.Unity.Agar](../../samples/Game.Unity.Agar/README.md).
Its [PostgresUserStore](../../samples/Game.Unity.Agar/Server/Hotfix/Users/PostgresUserStore.cs),
[RedisLeaderboardStore](../../samples/Game.Unity.Agar/Server/Hotfix/Leaderboard/RedisLeaderboardStore.cs)
and [RedisLeaderboardState](../../samples/Game.Unity.Agar/Server/App/Infrastructure/Redis/RedisLeaderboardState.cs)
demonstrate the two resource ownership patterns.

| Concern | Stable App | Hotfix |
| --- | --- | --- |
| PostgreSQL | Stable Npgsql dependency and [LeaderboardCalendar](../../samples/Game.Unity.Agar/Server/App/Leaderboard/LeaderboardCalendar.cs) State for the validated time zone | `Users/PostgresUserStore` registers root-owned NpgsqlDataSource in ComponentConfigureServices on data nodes, initializes schema/probes in Start and owns user SQL |
| Redis leaderboard | `RedisLeaderboardState` owns the connection and startup key prefix, with mechanical final disposal | `Leaderboard/RedisLeaderboardStore` connects/probes in Start, runs leaderboard operations, and closes gracefully in Stop |
| Consumers | Stable Actor fields and persisted DTOs | User, matchmaking and leaderboard behaviors and operations HTTP inject the concrete stores |
| Stateless tools | No State | `RoomRules`, `RoomNotifier`, `MatchmakingNotifier` remain normal components |
| Scheduled work | Stable Actor timer ownership | Matching ticks and room frame forwarding remain ActorTimer callbacks |

For example, changing user Save SQL replaces behavior on the next generation
while preserving the PostgreSQL pool. Changing Redis read logic preserves the
connection and key prefix. Editing Start's connection string selection does
not reconnect a running node. Restart to reconnect. The latest Redis Store
closes the connection created by the first generation through the same State.

Persistence tests use real PostgreSQL/Redis with isolated schemas and prefixes.
The dedicated three-node E2E verifies data/gateway/battle role behavior and real
client traffic. In-process framework hosts use the same component composition,
State discovery, validation and lifecycle implementation as DLL hosting.

## Upgrade from Application Modules

The framework removed `ILakonaModule`, its context, and the associated
discovery and runtime path without a compatibility adapter. Move stable
registrations to `ComponentConfigureServices`, business initialization
and teardown to Start and Stop, and cross-generation data to optional
marked State. Replace store interface injection with concrete component
injection. Migrate tests that overrode components, rebuild App and Hotfix
together, and restart the node.

For compiler diagnostics, see [Guardrails](../guardrails.md#component-diagnostics).
`LAKONA20061` covers component contracts, hooks, injection, and custom
App dependencies. `LAKONA20062` covers State declarations and executable
members. `LAKONA20063` catches direct ownership violations. A component
dependency cycle (`LAKONA20057`) remains an error even with custom
registration.
