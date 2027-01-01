# RPC Source Generation

Define a service interface, stable method IDs, and DTOs in C#. When the
project builds, Roslyn generates the clients and binders for the runtimes
it references. Changing a method means editing the contract and rebuilding
the consumers. There is no separate code generation step.

| Task | Where to look |
| --- | --- |
| Find a missing client or binder | [Project Configuration](#project-configuration) |
| Connect a Game client and use its generated API | [Generated Game Client](#generated-game-client) |
| Receive notifications for a service | [Notification Contract Association](#notification-contract-association) |
| Implement a Game server method | [Generated Hotfix Service Binding](../hotfix/service-binding.md#generated-binding) |
| Export browser assets | [Browser Client Generation](#browser-client-generation) |
| Change an emitter | [Generator Source Layout](#generator-source-layout) |

## Project Configuration

### Package and Project Roles

`Lakona.Rpc.Core` delivers the matching `Lakona.Rpc.Analyzers` compiler
assembly under NuGet's analyzer path. `Lakona.Rpc.Client` and
`Lakona.Rpc.Server` bring Core in transitively. A shared contract project
can reference Core directly. There is no separate analyzer package to
install.

A generated Game project sets one role per project file. Use the
corresponding entry in that project's `PropertyGroup`.

```xml
<!-- Shared -->
<LakonaProjectRole>Shared</LakonaProjectRole>

<!-- Server.App -->
<LakonaProjectRole>ServerApp</LakonaProjectRole>

<!-- Server.Hotfix -->
<LakonaProjectRole>Hotfix</LakonaProjectRole>
```

Roles are optional for standalone RPC. Matching ignores surrounding
whitespace and case. The Game.Server analyzer reports `LAKONA20048`
for unknown roles. Unity, Tuanjie, Godot, and ordinary .NET projects all
use the same role and runtime rules. No generation switches or client
assembly markers are required.

### Which Outputs to Expect

The role takes precedence over runtime references. In a project without
a role, use the combination of runtimes visible to the compilation.

| Role | Runtime references | C# output |
| --- | --- | --- |
| `Shared` | Contract project | Assembly role metadata only |
| `ServerApp` | Game server | Stable server binders and binding metadata. The Hotfix compiler also generates stable service proxies and call contexts. |
| `Hotfix` | Game server | No stable RPC output. The Hotfix compiler validates replaceable implementations. |
| None | RPC client only | `RpcClient`, service clients, and notification binders |
| None | Game client and RPC client, without the RPC server | RPC client output plus `LakonaGameClient` |
| None | RPC server only | Server binders and notification proxies |
| None | Both RPC client and RPC server | Both RPC outputs. No Game wrapper, even if the Game client runtime is present. |
| None | Neither RPC runtime | No client or server output |

Client and server output also requires at least one discoverable RPC
service. The `Shared` role emits metadata even without a service.

### Contract Discovery

For `LakonaProjectRole=ServerApp`, the RPC and Hotfix generators select
App-local services and at most one directly referenced Shared project
before checking service IDs. See [contract project selection](../hotfix/service-binding.md#contract-project-selection)
for assembly metadata, transitive references, and conflict diagnostics.
Standalone RPC searches the current compilation and referenced assemblies that reference `Lakona.Rpc.Core`,
regardless of assembly name. Only contract attributes defined by that assembly
participate. C# aliases work. Replace lookalike attributes with the official
ones and check for duplicate IDs if previously skipped assemblies now contribute
contracts.

Discovery visits namespaces and nested types once per selected assembly.
Public service and notification interfaces can be nested in public
non-generic classes. Nesting never creates a separate service ID scope.
All selected services must still have unique IDs.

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

Requests require a non-null root value. During migration, `LAKONA30007` warns
at an explicitly nullable request parameter. C# retains the existing interface
and wire behavior (a null request produces `BadRequest`). Web declarations
require a value. Move optional data into nullable DTO members, coordinating
any wire shape change with existing clients. Generated C# signatures preserve
nullable annotations on results and notifications. A generated notification
proxy rejects a null argument for a non-nullable reference before sending.
Nullable and unannotated notifications use the
[configured encoding](wire-protocol-v1.md) for null.

### Generated Namespaces

| Output | Default | Configuration |
| --- | --- | --- |
| Client | `Client.Generated` | `LakonaRpcGeneratedNamespace` |
| Standalone RPC server | `Server.Generated` | `LakonaRpcServerGeneratedNamespace` |
| Game server | `$(RootNamespace).Generated` | Set `RootNamespace`. RPC and Hotfix use the same derived namespace. |

A Game server with no root namespace falls back to `Server.App.Generated`.
Do not set a separate generated server namespace for Game projects.
The SDK and Lakona's transitive build assets expose configuration to
Roslyn as `build_property.*` values through `CompilerVisibleProperty`.
They also supply the resolved direct project assembly names used by
the App generators.

## Generated Game Client

Use the generated `LakonaGameClient` as the connection owner. In the
[Godot chat project](../../samples/Game.Godot.Chat/Client/Scripts/Login/LoginClient.cs),
the shared login service is available through `gameClient.Api.Shared.Login`.

```csharp
using Client.Generated;

await using var gameClient = new LakonaGameClient(options, callbackReceiver);
await gameClient.ConnectAsync(cancellationToken);

var login = gameClient.Api.Shared.Login;
```

The facade matches callback receivers statically and supplies a binding
action to `LakonaGameClientLifecycle` in `Lakona.Game.Client`. The runtime
creates each `RpcClientRuntime`, binds callbacks before starting it, and
keeps the same typed API target across connection replacements. Game
applications should never create a second `RpcClient`, call framework
handshake methods, build callback containers, or hard-code framework IDs.
Standalone RPC applications use `RpcClient` directly.

### Connection State

`ConnectionState` reports `LakonaGameConnectionState`. `IsConnected` is
true exactly in the `Connected` state. Both properties follow the current
connection generation during recovery. Check `Snapshot.Phase` separately
and let the game establish login. See
[Game Client Lifecycle](../session.md#game-client-lifecycle).

Both facades forward `ConnectionStateChanged` with `PreviousState` and
`CurrentState`. The Game client uses `LakonaGameConnectionStateChange`.
The RPC client uses `RpcClientConnectionStateChange`. Transitions are
delivered in order on the thread pool or the
[single-threaded host loop](architecture.md#single-threaded-client-scheduling).
Marshal UI updates to the appropriate main thread.

To use these members in an existing project, update the Game client,
RPC client, and RPC Core package containing the generator together.
Rebuild the client.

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

`[RpcNotificationContract]` marks an interface. The
`RpcServiceAttribute.NotificationContract` named argument on the service
is the sole association. The marker takes no service parameter.

- A referenced type must be a marked notification contract.
- A contract can belong to only one service. The generator checks the
  inverse mapping and rejects a second owner.
- An unreferenced marked contract produces no service-bound notification
  code.

Notification methods may use any legal name for their optional trailing
`CancellationToken` parameter. Both `void` and `ValueTask` proxies forward
that exact token to the send operation regardless of the parameter name.
Generated parameter declarations and references escape C# keywords
consistently, and notification parameters may share names with proxy members.

### Sending a Notification

Notification proxies use the declared service and notification ids and the
configured RPC serializer, regardless of interface names or whether a trailing
cancellation token has a default value.
For an already encoded payload, `DispatchEncodedNotificationAsync` checks the
callback service and method IDs, then forwards the bytes and push metadata
through `SendRawAsync`.

Game sends its framework control notifications with fixed IDs and
`LakonaInternalCodec` payloads through `SendRawAsync`. The Game client
registers matching raw handlers. The RPC generator cannot infer that
protocol from a callback type or method name.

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

## Browser Client Generation

The opt-in [Web client](../tool/web-client.md) uses the separate
`Lakona.Game.Web` analyzer in ServerApp. It links the existing service reader,
model, naming and assembly selection sources and emits only services declared
in the selected Shared assembly. DTO declarations follow reachable public
member types, including concrete generic arguments and nullable elements.
The module includes runtime code, enum constants, service methods and push
routes scoped by service. JSON discriminators produce tagged unions.
Both browser facades share one API
and callback map. The compiler adds a C# asset container to the App compilation.
Local startup or explicit export writes the browser files. `LAKONA41001`
reports unsupported Web contracts. This optional output is independent
of the C# client selection above.

## Upgrade to Rpc.Core 0.16.0

When upgrading to `Lakona.Rpc.Core 0.16.0`, remove the former
`LakonaRpcGenerateClient`, `LakonaGameGenerateClient`, and
`LakonaRpcGenerateServer` properties, their `CompilerVisibleProperty` entries,
and client assembly attributes, then rebuild. An attribute-provided namespace
moves to `LakonaRpcGeneratedNamespace`. Old generation properties have no effect.
RPC-only projects that previously disabled server generation now emit server
bindings whenever they reference the RPC server runtime. Keep contract-only
projects free of runtime references. Game projects must declare their actual
`Shared`, `ServerApp` or `Hotfix` role.

## Generated Code Contracts

### Calls, Ordering, and Diagnostics

Generated service calls return runtime `ValueTask` results directly. Void methods use
`RpcVoidTask.FromResult` to discard `RpcVoid` without adding an async task layer
which could reorder response continuations. Generated static `RpcMethod`
descriptors also include the contract's qualified name and method name for local
logs. Notification binders register the fully qualified callback contract and method name on both ends
for push logging. These names do not change wire IDs or serialization.
Existing two-ID
descriptors remain usable with numeric diagnostic fallback. See
[Ordered Message Entry](architecture.md#ordered-message-entry) for the runtime
ordering guarantee.

Generated type references preserve Roslyn's fully qualified representation,
including qualification inside generic arguments. Built-in type keywords such as
`string` and `int` remain valid C# keywords without a `global::`
prefix. Payload serialization support remains the selected serializer's concern.

Generated server binders use `RpcConnectionInfo`, `RpcNotificationChannel`, and
typed registration. They must not reference `RpcSession`, which stays behind
the runtime-internal boundary described in
[public-api-boundaries.md](public-api-boundaries.md).

Lifecycle behavior is tested in the client runtime, with generated-client
integration tests covering typed calls, callbacks, and recovery. Generator
tests retain C# 9 compilation and contract-binding checks.

### Ownership

- `Lakona.Rpc.Core` owns runtime attributes, shared contracts, and delivery of
  the matching compiler extension.
- The internal `Lakona.Rpc.Analyzers` project owns compile-time diagnostics and
  source-generation implementation.
- `Lakona.Tool` owns generated project files and package references, but does
  not write generated RPC glue as source files.

Generated bindings are compiler output. Do not maintain project-local
`Generated/` RPC folders, code generation scripts, editor postprocessors,
or tool manifests for routine generation.

## Generator Source Layout

The entry point in
[`LakonaRpcSourceGenerator.cs`](../../src/Lakona.Rpc.Analyzers/SourceGeneration/LakonaRpcSourceGenerator.cs)
reads options, discovers contracts, coordinates output, and reports
generation failures. Private helpers in
`src/Lakona.Rpc.Analyzers/SourceGeneration` are split by responsibility.
These partial classes add no public extension points.

| File suffix | Responsibility |
| --- | --- |
| `.Options.cs` | Configuration precedence, project roles, and automatic mode selection |
| `.SymbolReader.cs` | Contract discovery, symbol reading, and validation |
| `.ClientEmitter.cs` | RPC clients, facades, notification binders, and the Game client wrapper |
| `.ServerEmitter.cs` | Service binders and notification proxies |
| `.Models.cs` | Contract and facade data passed between reading and emission |
| `.Naming.cs` | Generated identifiers and parameter signatures |
| `.SourceWriter.cs` | Source text formatting and indentation |

`ServerAppRpcContracts.cs` supplies shared assembly selection and type
traversal to both analyzers. Keep RPC contract discovery, diagnostics,
facades, and binders in the RPC generator. Hotfix state accessors,
stable service proxies, Behavior-derived Actor access, generic Actor
call helpers, and Hotfix diagnostics belong to the Hotfix generator.
Factor common naming, type-display, and literal escaping into helpers
while keeping each emitter responsible for its own output.
