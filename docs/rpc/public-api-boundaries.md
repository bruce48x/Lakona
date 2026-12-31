# Lakona.Rpc Public API Boundaries

An RPC application defines shared service and notification contracts,
implements the services, and uses generated binders to connect them to a
host. Start standalone servers with `RpcServerHostBuilder` and Game
servers with `LakonaGameServer.RunAsync(args, configure)`.

Some public types exist so generated code in another assembly can reach
the runtime. Use the intended layer below to decide which APIs your
application or package can rely on.

## Reading by Task

| Task | Supported surface |
| --- | --- |
| Define a service, call it, or configure the host | [Stable User API](#stable-user-api) |
| Build a transport, serializer, or acceptor | [Stable Extension API](#stable-extension-api) and [protocol tools](#protocol-and-infrastructure-api) |
| Observe listeners or control request admission in a framework | [Framework Integration API](#framework-integration-api) |
| Connect independently shipped runtime packages | [Runtime Package Cooperation API](#runtime-package-cooperation-api) |
| Maintain a generator or its runtime bindings | [Generated-Support API](#generated-support-api) and [runtime cooperation](#runtime-cooperation-contract) |
| Change the Session implementation | [Runtime Internal API](#runtime-internal-api) |

## Commitment

**Stable** identifies the preferred supported surface. Follow the
[compatibility policy](../../CONTRIBUTING.md) even at `0.x`. Preserve
compatibility by default. A breaking change needs consumer-impact
analysis, a migration path, and a release plan.

Custom protocols, gateways, platform networking, security transforms,
and serializer choices require public extension contracts. The runtime keeps
`RpcSession` internal because it coordinates receive loops, dispatch, keepalive, request
pressure, scoped services, notifications, and shutdown for one
connection. A handwritten Session loop or `(serviceId, methodId)`
dictionary bypasses those guarantees. Lakona does not support direct
Session construction or custom server hosts as application extensions.

## API Layers

### Stable User API

#### Contracts and Descriptors

Declare contracts with `RpcServiceAttribute`, `RpcMethodAttribute`,
`RpcNotificationContractAttribute`, and `RpcNotificationAttribute`.
The generated facade shape and lifetime semantics are stable. See
[RPC Source Generation](source-generation.md).

Typed descriptors have supported constructors even though generated code
also consumes them. Both `RpcMethod<TArg, TResult>` and
`RpcNotificationMethod<TArg>` accept the two wire IDs. The four-argument
RPC constructor adds service and method names. The three-argument
notification constructor accepts an optional display name. `DisplayName`
is precomputed local diagnostic metadata and never changes wire identity.

#### Clients and Connection State

- `RpcClientOptions` for standalone RPC clients. `LakonaGameClientOptions` is
  an independent Game configuration type. It composes RPC options internally
  and does not expose a separate KeepAlive policy.
- `RpcClientRuntime` when used through generated clients or advanced client wiring.
- `RpcClientRuntime.ConnectionState`, `ConnectionStateChanged`,
  `RpcClientConnectionState`, and `RpcClientConnectionStateChange` for the
  synchronized local [RPC lifecycle](architecture.md#client-lifetime).
- Generated `LakonaGameClient.ConnectionState`, `ConnectionStateChanged`,
  `LakonaGameConnectionState`, `LakonaGameConnectionStateChange`, and
  its derived `IsConnected` property for the [Game connection lifecycle](../session.md#game-client-lifecycle),
  independently of business login and session phase.
- `RpcKeepAliveOptions` controls standalone RPC probes.
- `RpcException` and `RpcStatus` report [framework outcomes](status-error-model.md).
- `RpcUnhandledNotificationContext` and
  `RpcNotificationHandlerExceptionContext` through `RpcClientRuntime` events.
  See [notification diagnostics](architecture.md#callback-is-part-of-the-contract)
  for observer isolation.

#### Host Configuration

Use `RpcServerHostBuilder` to configure `RpcServerHost` and
`RpcServerLimits`. Generated service factories can receive
`RpcConnectionInfo` when they need a connection ID or optional remote
endpoint metadata. `RpcServerHostBuilder.UseShutdownTimeout` and
`RpcServerShutdownTimeoutException` define the
[bounded shutdown contract](architecture.md#host-shutdown).

Use `LakonaGameServerBuilder` for Game application services and
client-facing endpoints. The Game server owns its fixed TCP and
MemoryPack [cluster channel](../cluster.md#cluster-rpc-composition).

Standalone servers install `RpcServerHostBuilder.UseServiceExceptionHandler`.
Game servers register the delegate in Hotfix. Both use
`RpcServiceExceptionHandler` and `RpcServiceExceptionContext` for
[typed replies on handler failure](status-error-model.md#mapping-service-exceptions-to-a-declared-reply).

#### Transport, Serialization, and Logging

Use the official transport constructors, `KcpTransportOptions`, and
`KcpConnectionRejectedException` according to the
[transport contract](transport-contract.md). The supported serializer
constructors include both MemoryPack overloads.

- `Lakona.Rpc.Serializer.MemoryPack.MemoryPackRpcSerializer()`
- `Lakona.Rpc.Serializer.MemoryPack.MemoryPackRpcSerializer(MemoryPackSerializerOptions options)`

Set `RpcClientOptions.LoggerFactory`, `RpcServerHostBuilder.UseLoggerFactory`,
or `LakonaGameServerBuilder.ConfigureLogging` in the application.
Standalone client options and the server host builder accept
`RpcPayloadLoggingOptions` through `PayloadLogging`. See
[Logging](../logging.md) for provider lifetimes and Game payload options.

### Stable Extension API

Extension authors can rely on this layer for custom transports, serializers, and connection acceptors.

- `ITransport`, with the [lifecycle and ownership contract](transport-contract.md).
- `IRpcSerializer`, with the
  [writer ownership contract](architecture.md#transport-and-serializer-are-replaceable).
- `IRpcConnectionAcceptor`, with the
  [acceptance and cleanup contract](architecture.md#host-and-session-lifetime).
- `IRemoteEndPointProvider`.
- `RpcAcceptedConnection`.
- `RpcConnectionAdmissionDefaults`.
- `TransportFrame`, with the [frame ownership contract](architecture.md#frame-ownership).
- `RpcSerializerExtensions.SerializeFrame<T>` for extension authors that
  explicitly need a standalone owned payload frame outside the normal runtime
  envelope path.

This layer should have contract tests and clear documentation because third-party packages will compile against it directly.

### Framework Integration API

Higher-level frameworks observe connections and gate requests without
access to `RpcSession`.

| Integration point | Types and responsibilities |
| --- | --- |
| Listener | `IRpcServerLifecycleObserver` and `RpcServerListeningContext` report listen addresses and accept failures. |
| Connection admission | `RpcServerHostBuilder.UseSessionAdmissionGate` installs an `IRpcSessionAdmissionGate`. `RpcSessionAdmissionContext` and `RpcSessionAdmissionResult` carry identity and lifetime decisions before Session startup. |
| Session lifecycle | `IRpcSessionLifecycleObserver` and `RpcSessionLifecycleContext` expose connection identity. |
| Request gate | `IRpcSessionRequestGate`, `RpcSessionRequestGateContext`, and `RpcSessionRequestGateResult` control dispatch using connection and request metadata. |
| Service invocation | `RpcServerHostBuilder.UseServiceInvocationScope` and `IRpcServiceInvocationScope` keep a typed service call and its exception mapping on one framework lease. |

The server lifecycle observer receives the listen address in `OnListeningAsync`.
A hosting integration can implement `OnListenerFailed` to receive the address
and original exception when the accept loop fails. Its default implementation
is empty. Observers should signal their supervisor and return promptly so the
accept loop can finish.
Admission leases, cancellation, and terminal observer timing follow
[Host And Session Lifetime](architecture.md#host-and-session-lifetime).
Business services should continue to use generated contracts and binders.

### Runtime Package Cooperation API

The separately published client and server runtimes cooperate through one
Core-owned connection module. They need no friend-assembly access to
Core internals.

- `RpcConnectionChannel`.
- `IRpcScheduledTransport`, `RpcClientScheduler` and `RpcClientRuntime.Scheduler`
  let the transport select the execution policy for that connection. Hosts
  using the bundled WebSocket plugin need no application-level registration.

The channel serializes transport writes, tracks send and receive activity,
consumes keepalive ping/pong frames, measures RTT, and runs peer-liveness
probing. It is hidden from normal IntelliSense and is not an application
extension point. Client and server receive only application frames from it.

`RpcVoidTask`, dispatch-context and receive-admission binding, and
`RpcResponsePublicationScope` coordinate generated clients, Game sessions,
and Actor request context propagation. Keep these details behind the
application's scheduling and notification APIs.

### Generated-Support API

Generated support changes with the runtime package version.
`Lakona.Rpc.Core` carries the matching analyzer assembly. The descriptor
constructors described [above](#contracts-and-descriptors) remain
supported. The code emitted around them must match the runtime.

- `IRpcClient`.
- `RpcMethod<TArg, TResult>`.
- `RpcNotificationMethod<TArg>`.
- `RpcVoid`.
- `IRpcNotificationDispatchTarget` and `RpcNotificationPayloadHandler` for
  generated or framework-owned notification dispatch.
- `RpcClientRuntime.CallRawAsync(...)` and
  `RpcClientRuntime.RegisterRawNotificationHandler(...)` only for
  framework-owned generated or Lakona.Game control paths.
- `RpcGeneratedServicesBinderAttribute`.
- `RpcGeneratedServiceBinder`.
- `RpcServiceRegistry` and `RpcMethodDescriptor`.
- `RpcServiceRegistration<TService>` and `RpcNotificationChannel` as hidden
  generated/runtime cooperation types.
- `RpcRawHandler` and `RpcRawResult` for framework-owned control protocols.
- `LakonaGameClientLifecycle` in `Lakona.Game.Client` as hidden support for
  [generated Game clients](source-generation.md#generated-game-client).
  `LakonaGameClientCore` APIs remain available for custom client wrappers.

Breaking changes in this layer must be released together with analyzer changes and must tell users to rebuild source-generated code.

The raw `RpcClientRuntime` methods are public because generated client code may
live in user assemblies, but they are hidden from normal IntelliSense and are
not the recommended business RPC model. User-authored business calls should go
through generated typed clients and configured serializers.

### Runtime Internal API

This layer is assembly-internal and is not a user extension surface.

- `RpcSession`.
- `RpcSessionHandler`.
- Direct `RpcServiceRegistry.Register` frame-handler registration.
- `RpcSession.GetOrAddScopedService`.
- Low-level `RpcSession.SendNotificationAsync(serviceId, methodId, payload)`.

Generated code and framework binders must not reference these types.

### Protocol and Infrastructure API

Official and third-party packages use the same public protocol tools.
Core grants no privileged internal access to official transports. These
types support protocol testing, diagnostics, and transport implementation.

| Purpose | Types |
| --- | --- |
| Encode or decode envelopes | `RpcEnvelopeCodec`, `RpcFrameType`, `RpcRequestEnvelope`, `RpcResponseEnvelope`, `RpcPushEnvelope`, `RpcPushMetadata` |
| Manage decoded frame lifetimes | `RpcRequestFrame`, `RpcResponseFrame`, `RpcPushFrame` |
| Exchange probes | `RpcKeepAlivePingEnvelope`, `RpcKeepAlivePongEnvelope` |
| Frame a byte stream | `RpcProtocolLimits`, `LengthPrefix`, `LengthPrefixedFrameAccumulator` |
| Apply configured transformations | `TransportFrameCodec`, `TransformingTransport`, `TransportSecurityConfig` |
| Write pooled frames and payloads | `PooledFrameBufferWriter`, `RpcEnvelopePayloadWriter` |

The limits and their byte domains are defined in
[Resource Limits](wire-protocol-v1.md#resource-limits).

## Runtime Cooperation Contract

`RpcConnectionInfo` carries an opaque host-assigned `ConnectionId` and optional
remote endpoint metadata. Generated service factories receive it only when
service construction needs connection information.

Generated notification proxies use the hidden `RpcNotificationChannel` support
type. Business code continues to publish through generated notification
contracts. The proxy supplies the numeric IDs.

Generated proxies implement the two numeric dispatch paths on
`IRpcNotificationDispatchTarget`. Typed dispatch uses the bound endpoint
serializer. `DispatchEncodedNotificationAsync` validates the service and
method IDs and forwards the payload bytes and metadata on the bound connection.
The caller verifies serializer-profile compatibility.
String method names, object arrays, default interface
fallbacks, and exception-based capability detection are not compatibility
paths. Analyzer and runtime changes to this contract ship together.

Typed registrations and raw framework handlers share the
[server request dispatch path](architecture.md#server-request-dispatch).
Neither exposes the serializer, transport writer, receive loop, or service cache
to business code. Request validation and failure classification follow the
[Status and Error Model](status-error-model.md).

## Release and Documentation Rules

Keep custom transports, serializers, connection acceptors, and generated
binding available. Add a DI container abstraction to RPC service
construction only for a concrete requirement.

- RPC-only tutorials should use `RpcServerHostBuilder`. Lakona.Game tutorials
  should use `LakonaGameServer.RunAsync(args, configure)`. Both should rely on
  generated binders.
- Host examples must follow the
  [shutdown ownership contract](architecture.md#host-shutdown).
- Package READMEs should not teach direct `RpcSession` construction as the
  normal server path.
- API reference entries for runtime-internal types should warn that they are not
  user extension points.
- Breaking changes in generated-support APIs must mention analyzer/runtime
  version coupling.
- Changes to stable extension APIs must receive focused tests for affected
  behavior and compatibility, regardless of the release version number.

### Regenerate the API Reference

To regenerate the XML-comment API reference, build Rpc.Core, Rpc.Client and
Rpc.Server, then run `pwsh -NoProfile -File scripts/rpc/generate-api-reference.ps1`
from the repository root (or invoke that script by absolute path elsewhere).
`-Configuration` and `-Framework` select the normal `bin/<configuration>/<framework>`
XML inputs, defaulting to `Release` and `net10.0`. The script locates the repository
relative to its own file. Its default output is `blog/content/reference/api.md`.
Relative `-OutputPath` values are repository-relative and absolute paths are used
directly. Missing XML input fails before any output file is written.
