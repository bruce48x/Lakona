# RPC Source Generation

Lakona.Rpc uses Roslyn source generators as the normal RPC glue route for
generated Lakona projects and hand-written applications.

## Contract

RPC service interfaces, method ids, notification contracts, and DTOs live in a
shared assembly. `Lakona.Rpc.Analyzers` reads those contracts at compilation
time and emits:

- client facades and service clients
- notification binders
- server binders
- generated binder assembly metadata

For `LakonaProjectRole=ServerApp`, the binder and Hotfix generators share
[the same rules for selecting local and Shared contracts](../hotfix/service-binding.md#generated-binding)
before checking service IDs. Standalone RPC projects continue to search the
current compilation and referenced assemblies that reference `Lakona.Rpc.Core`,
regardless of assembly name. Only contract attributes defined by that assembly
participate. C# aliases work. Replace lookalike attributes with the official
ones and check for duplicate IDs if previously skipped assemblies now contribute
contracts. Discovery traverses
namespaces and nested types once per selected assembly. Public service and notification
interfaces nested in public non-generic classes are supported. Nesting does not
create a separate service-id scope: distinct services must still use unique ids.

Declare public non-generic service and notification interfaces with directly
declared, numbered, public instance methods. Empty marker interfaces may be
inherited. Bases with members, properties, generic methods, static methods,
by-reference parameters and ref-like payloads cannot define portable routes.
Move inherited operations onto the contract with explicit IDs after reviewing
which methods should be public. C# supports overloads with distinct IDs. Web
clients require distinct method names. The C# generator checks reserved types
and output filename collisions before emitting files. Use distinct interface
names even across namespaces when they would produce the same generated type.
Method and parameter keywords are escaped. When the request is named `ct`,
the extra cancellation parameter uses `cancellationToken`.

Generated type references preserve Roslyn's fully qualified representation,
including qualification inside generic arguments. Built-in type keywords such as
`string` and `int` remain valid C# keywords rather than receiving a `global::`
prefix. Payload serialization support remains the selected serializer's concern.

Requests require a non-null root value. During migration, `LAKONA30007` warns
at an explicitly nullable request parameter. C# retains the existing interface
and wire behavior (a null request produces `BadRequest`). Web declarations
require a value. Move optional data into nullable DTO members, coordinating
any wire shape change with existing clients. Generated C# signatures preserve
nullable annotations on results and notifications. A generated notification
proxy rejects a null argument for a non-nullable reference before sending.
Nullable and unannotated notifications use the
[configured encoding](wire-protocol-v1.md) for null.

Notification methods may use any legal name for their optional trailing
`CancellationToken` parameter. Both `void` and `ValueTask` proxies forward
that exact token to the send operation; no particular parameter name is
required. Generated parameter declarations and references escape C# keywords
consistently, and notification parameters may share names with proxy members.

Generated service calls return runtime ValueTasks directly. Void methods use
`RpcVoidTask.FromResult` to discard RpcVoid without adding an async task layer
which could reorder response continuations. Generated static `RpcMethod`
descriptors also include the contract's qualified name and method name for local
logs. Notification binders register the fully qualified callback contract and method name on both ends for push logging. These names do not change wire IDs or serialization. Existing two-id
descriptors remain usable with numeric diagnostic fallback. See
[Ordered Message Entry](architecture.md#ordered-message-entry) for the runtime
ordering guarantee.

Generated RPC glue is compiler output. New Lakona projects must not contain
project-local `Generated/` RPC source folders, codegen scripts, editor
postprocessors, or tool manifests for day-to-day RPC generation.

`Lakona.Rpc.Analyzers` is an internal assembly boundary, not a package users
install. `Lakona.Rpc.Core` carries the matching assembly under NuGet's analyzer
path; `Lakona.Rpc.Client` and `Lakona.Rpc.Server` bring Core in transitively.
Shared contract projects may reference Core directly.

## Browser client generation

The opt-in [Web client](../tool/web-client.md) uses the separate
`Lakona.Game.Web` analyzer in ServerApp. It links the existing service reader,
model, naming and assembly selection sources and emits only services declared
in the selected Shared assembly. DTO declarations follow reachable public
member types, including concrete generic arguments and nullable elements.
The module includes runtime code, enum constants, service methods and push
routes scoped by service. JSON discriminators produce tagged unions.
Both browser facades share one API
and callback map. The compiler adds a C# asset container to the App compilation.
Local startup or explicit export writes the browser files. LAKONA41001
reports unsupported Web contracts. The following table describes the
existing C# generator, which is independent of Web.

## Project Configuration

Generated Lakona Game projects declare these roles in their respective project files.

```xml
<!-- Shared -->
<LakonaProjectRole>Shared</LakonaProjectRole>

<!-- Server.App -->
<LakonaProjectRole>ServerApp</LakonaProjectRole>

<!-- Server.Hotfix -->
<LakonaProjectRole>Hotfix</LakonaProjectRole>
```

The RPC and Hotfix compiler extensions both derive the stable generated server
namespace from `$(RootNamespace).Generated`. `ServerApp` enables server RPC
glue and stable Hotfix service binding; `Hotfix` disables those stable outputs
and enables Hotfix-only validation and replaceable implementations. A Game
project must not set a separate generated server namespace.

The role and root namespace are exposed to Roslyn as `build_property.*` values through
`CompilerVisibleProperty`. `Server.App` owns stable generated RPC binders and
service-call contexts; `Server.Hotfix` owns replaceable implementations and
actor behavior. The complete ownership and dispatch contract lives in
[Generated Hotfix Service Binding](../hotfix/service-binding.md).

`LakonaProjectRole` is optional for RPC-only projects. Supported roles are
`Shared`, `ServerApp` and `Hotfix`. Role matching ignores case and surrounding
whitespace. The Game.Server analyzer reports `LAKONA20048` for unknown roles.
The SDK exposes `RootNamespace`. Lakona's transitive build assets expose the
role and supply resolved direct project assembly names to the App generators.

RPC-only projects outside Lakona Game may configure the generated server
namespace through `LakonaRpcServerGeneratedNamespace`.

Runtime references and project roles determine RPC client and server generation
for Unity, Tuanjie, Godot, and ordinary .NET projects. There are no generation
switches or client assembly markers. Projects must contain discoverable RPC service
contracts for any RPC glue to be emitted.

| Project role and runtime references | Generated output |
| --- | --- |
| No Game server role; RPC client runtime | RPC client glue |
| No Game server role; Game client and RPC client runtimes, no RPC server runtime | RPC client glue and `LakonaGameClient` |
| No Game server role; RPC server runtime | Server RPC glue |
| No Game server role; both RPC client and server runtimes | Both RPC client and server glue; no Game wrapper |
| `Shared` | Assembly role metadata only |
| `ServerApp` | Stable server RPC glue only |
| `Hotfix` | No stable RPC glue |

Generated clients do not contain a project-local RPC generation marker file.
Their generated client API is emitted into `Client.Generated`, configurable
through `LakonaRpcGeneratedNamespace`.

When upgrading to `Lakona.Rpc.Core 0.16.0`, remove the former
`LakonaRpcGenerateClient`, `LakonaGameGenerateClient`, and
`LakonaRpcGenerateServer` properties, their `CompilerVisibleProperty` entries,
and client assembly attributes, then rebuild. An attribute-provided namespace
moves to `LakonaRpcGeneratedNamespace`. Old generation properties have no effect.
RPC-only projects that previously disabled server generation now emit server
bindings whenever they reference the RPC server runtime. Keep contract-only
projects free of runtime references; Game projects must declare their actual
`Shared`, `ServerApp` or `Hotfix` role.

The generator emits `LakonaGameClient` in the same namespace as
the generated `RpcClient`. The wrapper supplies the typed API and static callback
receiver matching. `LakonaGameClientLifecycle` in `Lakona.Game.Client` owns the
runtime behavior described in [Game Client Lifecycle](../session.md#game-client-lifecycle).
Business RPC services are
exposed through `gameClient.Api`, so game client code uses the generated wrapper
as its single connection entry point.

The generated Game facade also exposes `ConnectionState`
(`LakonaGameConnectionState`) and `IsConnected`. The latter is derived strictly
from the `Connected` state. Both follow the current connection generation across
recovery; they do not substitute for business login or `Snapshot.Phase`. See
[Game Client Lifecycle](../session.md#game-client-lifecycle) for state transitions.
The facade forwards `ConnectionStateChanged` with `LakonaGameConnectionStateChange`
(`PreviousState`, `CurrentState`). The plain generated `RpcClient` forwards its
runtime's event with `RpcClientConnectionStateChange`. Both deliver ordered
notifications on the thread pool; UI code must marshal to its main thread.
When updating an existing project to use these members, update the Game client,
RPC client, and RPC Core package containing the generator together, then rebuild
the source-generated client.

Generated application code should look like this:

```csharp
using Client.Generated;

await using var gameClient = new LakonaGameClient(options, callbackReceiver);
await gameClient.ConnectAsync(cancellationToken);

var login = gameClient.Api.Shared.Login;
```

Users should not construct or store the generated `RpcClient`, invoke framework
handshake methods, create callback binding containers, or hard-code framework
RPC ids. `RpcClient` remains an RPC-only client; the generated game wrapper is
the stable Game entry point. Its connection and recovery contract is documented
in [Session Lifecycle](../session.md).

The generated wrapper passes a callback-binding action to the runtime; the
runtime creates and owns each `RpcClientRuntime` and invokes that action before
starting it. The same API dispatch target survives connection replacement.
Connection, recovery, and disposal behavior are defined in
[Game Client Lifecycle](../session.md#game-client-lifecycle).
Lifecycle behavior is tested in the client runtime, with generated-client
integration tests covering typed calls, callbacks, and recovery. Generator
tests retain C# 9 compilation and contract-binding checks.

## Ownership

- `Lakona.Rpc.Core` owns runtime attributes, shared contracts, and delivery of
  the matching compiler extension.
- The internal `Lakona.Rpc.Analyzers` project owns compile-time diagnostics and
  source-generation implementation.
- `Lakona.Tool` owns generated project files and package references, but does
  not write generated RPC glue as source files.

## Notification Contract Association

```csharp
[RpcService(10, NotificationContract = typeof(IPlayerCallback))]
public interface IPlayerService
{
    // RPC methods
}

[RpcNotificationContract]
public interface IPlayerCallback
{
    [RpcNotification(1)]
    void OnMatchmakingStatus(MatchmakingStatusUpdate update);
}
```

`[RpcNotificationContract]` is a parameterless interface marker. The
`RpcServiceAttribute.NotificationContract` named argument is the single
association authority: the generator discovers every marked notification
contract and associates it with the service that names it, without reading any
service pointer from the marker.

The generator rejects a service whose `NotificationContract` refers to a type
that is not a marked notification contract, and it validates the association
as one-to-one: a notification contract referenced by more than one RPC service
is an error, so the reverse ownership is proven by explicit inverse-map
validation instead of duplicated declaration. A marked but unreferenced
notification contract stays unused and produces no service-bound notification
glue.

## Automatic service registration

Use matching versions of the RPC analyzer and server runtime. The generated
assembly binder uses the runtime's registration batch and factory resolver.
It scans its own assembly once and excludes generated client proxies by type.
Each service needs one concrete, closed, non-nested implementation. Services
without notifications require a public parameterless constructor. For a
notification service, an exact public one-argument callback constructor wins.
Otherwise one compatible wider argument is accepted. Multiple wider choices
require an explicit factory. With no matching callback constructor, a public
parameterless constructor is used.

Each automatic assembly bind publishes service registrations, handlers and
notification names together. A failure keeps earlier explicit registrations
and discards the failed batch. Retry on a corrected assembly or configure
an intentional subset with individual binders. Constructor bodies run later
when a connection needs its service. External side effects in custom binders
cannot be rolled back. Complete registration before starting the host.

## Generator Maintainability

Generators are allowed to hide runtime glue from user projects, but they must
not become an unbounded compatibility layer. When a generator emits multiple
runtime products, the implementation should be split by product boundary:

- RPC contract discovery, diagnostics, client facades, notification binders,
  and server binders belong to the RPC generator boundary.
- Hotfix state accessors, stable RPC service proxies, behavior-derived actor
  access, generic actor call helpers, and hotfix diagnostics are separate hotfix
  generator products even when they are packaged in one analyzer assembly.
- Shared naming, type-display, and literal-escaping helpers should be factored
  as helpers, not used as a reason to keep unrelated emitters in one large
  generator file.

Generated server binders use `RpcConnectionInfo`, `RpcNotificationChannel`, and
typed registration. They must not reference `RpcSession`, which stays behind
the runtime-internal boundary described in
[public-api-boundaries.md](public-api-boundaries.md).

## Generator Source Layout

`src/Lakona.Rpc.Analyzers/SourceGeneration` keeps the generator entry point in
`LakonaRpcSourceGenerator.cs`: it reads options, discovers contracts, coordinates
output, and reports generation failures. Its existing private helpers are grouped
by responsibility in partial-class files; this does not add extension points or
change their visibility.

| File suffix | Responsibility |
| --- | --- |
| `.Options.cs` | Configuration precedence, project roles, and automatic mode selection |
| `.SymbolReader.cs` | Contract discovery, symbol reading, and validation |
| `.ClientEmitter.cs` | RPC clients, facades, notification binders, and the Game client wrapper |
| `.ServerEmitter.cs` | Service binders and notification proxies |
| `.Models.cs` | Contract and facade data passed between reading and emission |
| `.Naming.cs` | Generated identifiers and parameter signatures |
| `.SourceWriter.cs` | Source text formatting and indentation |

All suffixes belong to `LakonaRpcSourceGenerator`. The generated Game client wrapper
remains in the client emitter.

Notification proxies use the declared service and notification ids and the
configured RPC serializer, regardless of interface names or whether a trailing
cancellation token has a default value.
For an already encoded payload, `DispatchEncodedNotificationAsync` checks the
callback service and method IDs, then forwards the bytes and push metadata
through `SendRawAsync`.
Game framework control notifications are owned by Game: the server sends their
fixed ids and `LakonaInternalCodec` payloads through `SendRawAsync`, and the Game
client registers the matching raw handlers. The RPC generator does not infer
this protocol from callback type or method names.
