# Generated Hotfix Service Binding

To add an RPC, declare the shared contract, implement its methods in
`Server.Hotfix`, and expose the service on a client listener. The build
generates the stable proxy, call types, and binder. For HTTP, declare
the route directly on its Hotfix handler and select the service on an
HTTP listener.

| Entry point | Declaration | What selects the implementation |
| --- | --- | --- |
| Client RPC | `[RpcService]` in Shared or App | Stable contract and numeric method ID |
| Application HTTP | `[LakonaHttpService]` in Hotfix | Initial service, method, and route mapped to a host-assigned slot |
| Lifecycle callback | Stable interface implemented by `[HotfixLifecycle]` | Interface type and, for a Game Session, the selected handler identity |

All three paths run with a lease on the selected generation. For how
that generation becomes current, see [Hotfix Architecture](architecture.md).
For deploying it, see [Packaging and Deployment](../deployment.md).

## Generated Binding

The generated starter already sets the Shared role. For a custom project
or a missing service, check [contract project selection](#contract-project-selection)
before debugging endpoint exposure.

### Declare the Shared Contract

The [Godot chat contract](../../samples/Game.Godot.Chat/Shared/Contracts/Chat/ChatProtocols.cs)
defines two RPCs and one notification.

```csharp
[RpcService(RpcContractIds.Services.Chat, NotificationContract = typeof(IChatCallback))]
public interface IChatService
{
    [RpcMethod(RpcContractIds.ChatServiceMethods.BindAsync)]
    ValueTask BindAsync(ChatBindRequest req);

    [RpcMethod(RpcContractIds.ChatServiceMethods.SendAsync)]
    ValueTask SendAsync(ChatSendRequest req);
}

[RpcNotificationContract]
public interface IChatCallback
{
    [RpcNotification(RpcContractIds.ChatNotifications.MessageReceived)]
    void OnMessageReceived(ChatMessage msg);
}
```

The service's `NotificationContract` property establishes the callback
association. The interface needs only `[RpcNotificationContract]`.
Keep stable numeric IDs in the contract and use the same DTOs on the
server and client.

### Implement Every Method

The stable App build generates `ChatServiceCall<TRequest>` from
`IChatService`. Each Hotfix method takes that exact type with the
corresponding request. A different wrapper around the same request
cannot bind to the typed delegate.

This shortened version keeps both entry points from the
[chat implementation](../../samples/Game.Godot.Chat/Server/Hotfix/Chat/ChatService.cs).
The sample's `BindAsync` needs no callback registration because the
session already owns the binding. `SendAsync` looks up the sender's
session and calls the room Actor.

```csharp
[HotfixService(typeof(IChatService))]
internal sealed class ChatService
{
    private readonly ActorAccess _actors;
    private readonly ChatNotifier _notifications;

    public ChatService(ActorAccess actors, ChatNotifier notifications)
    {
        _actors = actors;
        _notifications = notifications;
    }

    public ValueTask BindAsync(ChatServiceCall<ChatBindRequest> call) => default;

    public async ValueTask SendAsync(ChatServiceCall<ChatSendRequest> call)
    {
        var session = call.CurrentSession
            ?? throw new InvalidOperationException("Chat requires an active Game Session.");
        var result = await _actors
            .Startup<ChatRoomActor>(ChatRoomIds.Global)
            .CallAsync(
                static behavior => behavior.SendAsync,
                new ChatRoomSendRequest
                {
                    Session = session,
                    Text = FilterMessage(call.Request.Text ?? "")
                });
        if (result is not null)
            _notifications.Message(result.Recipients, result.Message);
    }

    private static string FilterMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "<empty>";
        var filtered = text.Length > 500 ? text[..500] : text;
        return filtered.Replace("badword", "***", StringComparison.OrdinalIgnoreCase);
    }
}
```

The generated readonly call exposes `Request`, `ConnectionId`,
`CurrentSession`, `CurrentSessionItems`, `Services`, `Actors`, and
`GameServer`. The framework's `HotfixServiceCall<TRequest>` supports
dispatch internally. Use the service-specific type in the method.

A call has no connection-scoped callback. Inject `IClientNotifications`,
usually through a domain notifier such as `ChatNotifier`, and target a
`GameSessionKey`. The framework handles admission, best-effort or reliable
delivery, cluster routing, and reconnects. Before a session exists, return a response
or establish a Game Session. There is no second notification path for a
bare connection. See [Publishing Notifications](../session.md#publishing-notifications).

### Contract Project Selection

Server.App owns its local `[RpcService]` interfaces. It can also use one
directly referenced Shared project. In the contract project's `PropertyGroup`,
set the role once. The generated starter already includes this setting.

```xml
<LakonaProjectRole>Shared</LakonaProjectRole>
```

The analyzer supplied by `Lakona.Rpc.Core` writes the role into the contract
assembly's metadata. Add a direct `ProjectReference` from Server.App to this
project. The RPC binder and Hotfix generators include **all** its RPC services
before validating service IDs or generating notification helpers. Project and
assembly names can differ. Unmarked libraries, transitive projects and NuGet
dependencies contribute no services.

An App with only local contracts needs no Shared project. Multiple direct
Shared references produce `LAKONA20067` listing the conflicting assemblies.
Keep the RPC interfaces for one App in a single Shared project. Separate Apps
can reference the same Shared project. DTOs can live in ordinary libraries.

The ServerApp compiler records each selected interface and its exact call type
in `HotfixRequiredServiceAttribute`. Both the Hotfix compiler and host read
the [paired App](architecture.md#contract-discovery). Endpoint configuration
only controls exposure. Every declared service needs an implementation even
when a node excludes it from all endpoints.
During compilation, `LAKONA20065` reports undeclared RPCs, missing or duplicate implementations,
incorrect call contexts, method names, requests, results and method IDs.
The loader looks up each generated binding by stable contract and numeric ID
in the [contract manifest](architecture.md#contract-discovery) and verifies
the signature against the deployed interface.

### Select Listener Exposure

Generated `Program.cs` registers the selected transport and serializer
implementations along with other host infrastructure. Names in
configuration must match those registrations.
`LakonaGameServer.RunAsync` discovers the generated `LakonaRpcServiceBinder`
adapters in the application assembly. Keep business services, Actor
startup, cluster RPC selection, and manual binding calls out of `Program.cs`.

Per endpoint, `RpcServices` can list individual service names or select the
entire catalog with `["*"]`. `ExcludeRpcServices` removes named services.
An empty selection exposes no application RPCs. These settings change
reachability. They never waive a required implementation. See
[service selection](../configuration.md#service-selection),
[generated startup](../tool/generation-architecture.md#server-renderers),
and [cluster RPC](../cluster.md#cluster-rpc-composition).

### What the Build Generates

Stable service proxies, endpoint binders, and required-service metadata
belong exclusively to `Server.App`. The same generator package can run
in both projects. Hotfix compiles `[HotfixService]` and `[HotfixLifecycle]`
implementations, Behavior-derived Actor references, and generic call
helpers. It must never emit a second `*ServiceProxy` or binder for a
shared contract.

## Application HTTP Binding

Use `[LakonaHttpService]` and `[LakonaHttpEndpoint]` directly in Hotfix.
The HTTP path requires no stable application interface or user-assigned
numeric method ID.

```csharp
[LakonaHttpService("operations")]
public sealed class OperationsHttpService
{
    [LakonaHttpEndpoint("POST", "/operations/player/inspect")]
    public ValueTask<LakonaHttpResponse> InspectAsync(LakonaHttpCall call)
    {
        return new ValueTask<LakonaHttpResponse>(
            LakonaHttpResponse.Json(new { traceId = call.Request.TraceIdentifier }));
    }
}
```

The compiler records every handler in the Hotfix contract manifest.
`Lakona:Http:Listeners[]:Services` selects the service names exposed on
each socket. The first generation establishes the local route manifest
and the host assigns deterministic endpoint slots. Validation binds
typed delegates for each candidate. Adding or removing an exposed route,
or changing its service, method, or path, requires restart. Renaming the
C# handler is allowed.

A handler must be a public instance non-generic method with exactly one
`LakonaHttpCall` parameter and a `ValueTask<LakonaHttpResponse>` result.
Unknown services, duplicate service names or listener routes, reserved
management routes, mismatched handlers, and manifest drift prevent
publication.

The call provides a bounded, detached request snapshot, cancellation
token, generation provider, Actor runtime, and game-server API. It
exposes no `HttpContext`. Treat request buffers and collections as
read-only, observe cancellation, and return a materialized response.
The lease holds one generation through the response write. See
[Application HTTP](../http.md).

## Hotfix Service Dependencies

### Construction and Concurrency

`[HotfixService]` and `[HotfixLifecycle]` implementations must be sealed,
non-generic concrete classes with instance entry methods. They must have one
public constructor, or one public constructor marked with
`[ActivatorUtilitiesConstructor]`. Missing dependencies, open generic
implementations, multiple unmarked public constructors, and activation failures
fail hotfix validation or reload before the candidate generation is published.

A dispatch module has one instance per generation. Calls can overlap.
The dispatch layer disposes that instance only after retirement and
in-flight calls drain. Keep constructor dependencies in private readonly
fields or private get-only auto-properties assigned directly from
activation parameters. Do not retain mutable fields, collections,
request values, background work, or subscriptions that outlive disposal.

Keep request state in the readonly call and method locals. Use Actors
for mutable business state, Game Sessions for session metadata, and
[components](components.md) for node-local resources.

### Choosing a Registration

| Dependency | Where to register it | Lifetime |
| --- | --- | --- |
| A reloadable application dependency | `[HotfixConfigureServices]` | A singleton lasts one generation |
| A role-specific stable resource | `[ComponentConfigureServices]` on its component | Root singleton shared across generations |
| A host-wide service | App `AddServices` | Stable root |
| A component or marked State | Framework registration | One component per generation, one State per root |
| `[HotfixService]` or `[HotfixLifecycle]` module | Dispatch layer | One per generation |

Constructors declare dependencies. Resolve generation-local registrations
first and unshadowed stable services second. An ordinary generation-local
service can shadow a root registration. Component and State registrations
are reserved. Stable dependencies must never capture Hotfix types.

A Hotfix assembly has at most one `[HotfixStartup]` root. Its
`[HotfixConfigureServices]` can call explicitly ordered extension methods.
Normal Microsoft DI ordering applies. Multiple roots reject the candidate
before any method runs. The diagnostic lists conflicts in stable type-name
order. See [Startup Configuration](architecture.md#startup-configuration).

Stable component resources are registered on the HotfixComponent in Hotfix
using `[ComponentConfigureServices] public static void
ConfigureServices(IServiceCollection services, IConfiguration configuration)`.
It runs once before root Build, following the component's NodeRole, and does not
run during Hotfix Validate/reload. Its singleton services persist across
generations. Factories are materialized once through root DI, then their Hotfix
delegates are cleared so the original generation can unload. This entry accepts
only closed stable types with unkeyed singleton type/factory registrations.
See [stable component registration](./components.md#stable-service-registration)
for ordering and ownership. `[HotfixConfigureServices]` still registers services
owned by each Hotfix generation.

### Map a Service Exception to a Reply

Business exceptions can derive directly or indirectly from
`System.Exception` in Hotfix. Construct them with `new` using runtime
data. Do not register them as components. `LAKONA20060` flags a misplaced
`[HotfixComponent]`. Unmarked exceptions stay out of component registration
and dependency prechecks.

To translate an exception into a declared reply, register the handler
in the generation's startup class.

```csharp
[HotfixConfigureServices]
public static void ConfigureServices(IServiceCollection services)
{
    services.AddSingleton<RpcServiceExceptionHandler>(context =>
        context.ResponseType == typeof(StageStartReply)
            ? new StageStartReply { RespStatus = new RespStatus { StatusCode = 1000 } }
            : null);
}
```

`RpcServiceExceptionHandler` is in `Lakona.Rpc.Server`. The client-facing
endpoint pins the generation before invoking a typed method with a reply.
Its generated service proxy and exception handler use that generation until
the reply is serialized. After publication new calls use the replacement.
Registering `RpcServiceExceptionHandler` in `Server.App` causes Game host build
to fail, even when Hotfix also registers one. Removing the Hotfix registration
in a later generation restores `InternalError` for new calls with unhandled exceptions.
See [mapping service exceptions](../rpc/status-error-model.md#mapping-service-exceptions-to-a-declared-reply).

### Component Injection

[Hotfix Components](./components.md) use one public constructor and concrete,
required, unkeyed injection. The generated singleton cannot be overridden,
aliased, factory-created or injected as a collection. These restrictions apply
to every component consumer. Framework and third-party infrastructure interfaces
remain supported. A HotfixComponent's custom ServerApp dependencies must be
concrete marked ComponentState, even when used through read or method calls.
App interfaces and wrappers cannot hide them. State contains data and mechanical
disposal only. See [Hotfix Components](components.md) for the declaration rules.
`LAKONA20057` reports component constructor cycles as errors even when custom
registration exists. `LAKONA20061` validates the component contract. All effective
components activate at initial startup, including tools without hooks. Validate
checks metadata without running ComponentStart.

### What Validation Can Prove

Before activating dispatch modules, validation also inspects the effective
registrations of every `[HotfixComponent]`, including tools without lifecycle
hooks. For implementation types with one public constructor it
walks constructor dependencies without creating instances. Known missing
registrations, cycles, invalid implementation types, and a singleton's
generation-local scoped dependencies reject the candidate with a dependency
chain and repair advice. Exact registrations take precedence over open generic
registrations. The last registration wins for a single service. Collections
check every applicable local registration, allow empty results, and exclude
open registrations whose generic constraints cannot be satisfied. Optional
parameters may use their default when the service is absent.
An explicit collection registration replaces the synthesized local collection.

Open generic implementation registrations retain native DI activation, so their
constructor parameters must be available in the generation container (or have
optional defaults). Stable-provider registrations cannot satisfy these direct
dependencies. Register the dependency locally or use an explicit closed generic
registration to enable fallback activation. A local non-generic dependency has
its own fallback activation and may still depend on stable services. The
precheck follows this distinction for each constructor.

A stable provider's `IServiceProviderIsService` metadata establishes availability
without resolving stable services. For ordinary unkeyed fallback activation,
the metadata lookup checks the generation first and then the root. An explicit
`[ActivatorUtilitiesConstructor]` can therefore use root-only dependencies.
If either provider lacks metadata, the wrapper returns no availability query
and lets activation use the normal constructor fallback. The RPC exception
policy remains generation-local. The stable provider's dependency graph and lifetimes
are not inspected. For ordinary infrastructure dependencies, explicit instances replace
constructor
requirements. Infrastructure factories, keyed parameters, multiple constructors, recursively
expanding generic registrations, and stable providers without service metadata
produce coverage warnings instead of speculative missing-service errors. These
paths are not executed by the metadata precheck. Successful validation/reload
with coverage warnings reports `SucceededWithWarnings`. Admin responses and
status include `lastOperationWarnings`. Exercise the indicated resolution in an
activation test before deployment. The precheck does not analyze service-locator
calls inside user methods or impose a timeout on arbitrary user code.

During candidate activation, re-entering the same guarded registration fails
with an actionable dependency-cycle error instead of recursively activating
through the stable-provider fallback. Tracking uses registration identity, so
legitimate multiple registrations of one service type remain supported. A failed
candidate leaves the current generation published and permits a later corrected
reload.

### Why There Are Two Providers

Do not add a second export registry, stable-service bridge, or allow-list that
duplicates root-provider registration. It would not remove the stable and
generation-local object graphs because they have different owners and
lifetimes, and a generic service-locator bridge would make constructor
dependencies less explicit. An explicit capability boundary becomes
appropriate only if Hotfix is later allowed to host untrusted third-party code
or receives a concrete tenant-isolation requirement.

## Session Lifecycle Boundary

Lifecycle modules use `[HotfixLifecycle]` and directly implement their stable
interfaces, for example `class ChatSessionLifecycle : IGameSessionLifecycle`.
The runtime discovers implemented lifecycle interfaces and calls them directly,
including explicit and inherited implementations. Session handlers are selected
with `StartSessionAsync<TLifecycle>` and may have multiple implementations of
`IGameSessionLifecycle`. Other lifecycle contracts retain unique interface binding.
Session selections retain stable names only, and publication rejects removal of
a handler referenced by a live session or pending expiration callback.
Lifecycle contracts accept
`HotfixLifecycleCall<TRequest>` themselves. This wrapper contains only `Request`.
Dependencies are constructor-injected, and it does not implement `IHotfixCallContext`.
No method attributes or numeric IDs
are required. The caller holds a runtime lease until the callback completes,
preserving generation services and timer scope. One generation owns one instance per module,
even when that module implements several lifecycle contracts. Ordinary RPC
`[HotfixService(typeof(...))]` binding retains its request-to-call adaptation.

Generated code can call framework APIs to start or terminate a session
and publish notifications. It never needs an endpoint name. Keep
`GameSessionKey` on the server. Shared RPC DTOs, client code, and
MemoryPack formatters must never expose, serialize, store, or echo it.
See [Session Lifecycle](../session.md) for disconnect, expiration,
termination, and resume behavior.

## Generated Project Shape

Generated docs use the three routine editing areas defined by
[Default Experience](../tool/default-experience.md#user-facing-project-shape).
For binding specifically, shared contracts belong in `Shared/Contracts/**`,
stable generated binding remains in `Server/App/**`, and user-authored RPC,
Application HTTP, lifecycle, and Actor behavior implementations belong in
`Server/Hotfix/**`.

Keep presence cleanup, matchmaking, room leave, and session business
policy in Hotfix. When a lifecycle event occurs, the framework bridge
acquires the current lease and calls the interface directly. Do not
name lifecycle classes `*LifecycleService` or teach users to maintain
App lifecycle bridges, runtime contract files, raw `RpcSession` subscriptions,
or generated proxy and endpoint files by hand.

### Dispatch Requirements

`IHotfixServiceInvoker` is the required gateway for generated RPC and
HTTP dispatch. Keep its numeric method IDs and host-assigned slots.
Do not add string dispatch or default implementations that postpone an
unsupported operation until runtime.

RPC, HTTP, and Actor calls use cached typed delegates. Warm calls must
not construct method-name keys, type arrays, or argument arrays or invoke
user methods through reflection. Stateless static policy helpers follow
the [Hotfix class-role rules](architecture.md#code-and-state-ownership)
and cannot serve as dispatch entry points.

### Validation Requirements

Tests and source scans should reject these patterns in generated projects.

```txt
class LoginServiceProxy
class ChatServiceProxy
ServiceBindingConfigurator
GeneratedServiceEndpoints
HotfixRpcService(
EndpointName
GameEndpointName
RpcSession.Disconnected +=
```

Allow those names only in negative tests that verify they remain forbidden or
in release notes.
