# Application HTTP

Use Application HTTP for a payment notification, an operations tool, or
another caller that sends a request and expects a response. The caller
needs no Game Session. A Hotfix handler can still call the same Actors
and components as a game client RPC.

A route has two parts. Declare its HTTP contract and handler together in
`Server.Hotfix`. Select the service on a listener in server configuration.
The stable host owns the socket, bounds the request, and writes the
response.

## Traffic Planes

| Plane | Purpose | Game Session | Distributed admission |
| --- | --- | --- | --- |
| Application RPC | Bidirectional game-client calls, callbacks, recovery, reliable push | Optional and explicit | Required |
| Application HTTP | Product request/response work such as operations and payment notifications | None | Required |
| Management HTTP | Framework health, diagnostics, and Hotfix administration | None | Remains available while business admission is closed |
| Cluster RPC | Membership, Actor routing, notification relay, and recovery traffic | None | Governed by the cluster protocol |

An operations backend that reads or changes player data belongs on
Application HTTP even if its users call it an admin system. Reserve
`/_lakona/**` for framework operations. In particular, the optional
`/_lakona/health/cluster` route reports a local committed Membership
snapshot. It defaults to disabled and establishes neither quorum nor
[readiness](guardrails.md#readiness-scope).

## Expose a Service

### Declare a Handler

Start with a small read-only endpoint in `Server.Hotfix`. This one
returns the trace identifier that the host assigned to the request.

```csharp
using System.Threading.Tasks;
using Lakona.Game.Server.Http;

[LakonaHttpService("operations")]
public sealed class OperationsHttpService
{
    [LakonaHttpEndpoint("GET", "/operations/trace")]
    public ValueTask<LakonaHttpResponse> TraceAsync(LakonaHttpCall call)
    {
        call.CancellationToken.ThrowIfCancellationRequested();
        var reply = LakonaHttpResponse.Json(new { traceId = call.Request.TraceIdentifier });
        return new ValueTask<LakonaHttpResponse>(reply);
    }
}
```

The service name `operations` connects the declaration to configuration.
The C# method name `TraceAsync` is an implementation detail. Keep
`Program.cs` focused on infrastructure. The host maps the endpoint without
an application `MapGet`, `MapPost`, `RequestDelegate`, or product
middleware in Server.App.

### Listener Configuration

Add an entry to `Lakona:Http:Listeners[]`. The example exposes only
`operations` on loopback. The `Id` names the socket for operators.
`Services` lists the contracts available there. Client RPC listeners
remain under `Lakona:Endpoints[]`.

```json
{
  "Lakona": {
    "Http": {
      "Listeners": [
        {
          "Id": "local-tools",
          "Host": "127.0.0.1",
          "Port": 21000,
          "Services": ["operations"]
        }
      ]
    }
  }
}
```

Build the project and restart the host to install the initial route.
Once the node is ready, request the endpoint.

```bash
curl --include http://127.0.0.1:21000/operations/trace
```

Expect HTTP 200 and a JSON object with `traceId`. For a handler that
uses route values, validates an account, and queries a store, see
[Agar operations](../samples/Game.Unity.Agar/Server/Hotfix/Operations/AgarOperationsHttpService.cs).
See [Configuration](configuration.md#application-http) for listener
limits and a two-socket example.

### Listener Isolation

One Kestrel server can bind several sockets. Lakona selects the listener
from the accepted connection's local address and port before ASP.NET
route matching. The client-controlled `Host` header cannot select another
listener. Within one listener the route key is the HTTP method and route
pattern, compared case-insensitively.

Different listeners can expose the same method and path with different
contracts. A literal, parameterized, catch-all, or differently cased route
on one socket cannot shadow a route on another. Only services selected by
at least one listener on this node enter its HTTP route manifest and
constructor activation set. Unselected services need no local dependencies.

## Hotfix Owns Product Behavior

| Layer | Responsibilities |
| --- | --- |
| Stable host | HTTP parsing, request limits, deadlines, trace identity, distributed admission, typed dispatch, and writing the materialized response |
| Hotfix handler | Input validation, product authorization, Actor selection, persistence orchestration, headers, status codes, and response content |
| State-owning Actor | Authoritative decisions about player or room state, including operations initiated on another node |

For a payment webhook such as `POST /payments/notify`, verify the provider's
signature against the exact `call.Request.RawBody` bytes before transforming
the body. Enforce idempotency and complete durable acceptance in the game's
inbox or transaction before acknowledging success. Lakona supplies no
durable webhook queue. An operations handler must likewise decide which
actions the operator may perform on a player.

### Request and Response Values

`LakonaHttpCall` is a readonly value. It exposes `Request`, `Services`,
`Actors`, `GameServer`, and `CancellationToken`. Its
[request snapshot](../src/Lakona.Game.Server/Http/LakonaHttpRequest.cs)
contains the raw body, headers, query, route values, authenticated name
when available, remote endpoint, and trace identifier. Treat all buffers
and collections as read-only. They are request-owned copies detached
from `HttpContext`, with no deep immutability guarantee.

The host rents a small scratch buffer, allocates accumulation storage
only when bytes arrive, and uses a shared empty array for empty bodies.
It checks the actual byte count even without `Content-Length`. Returning
the buffer on completion, cancellation, or failure cannot change an
accepted snapshot.

The listener ID stays in the host. If two sockets require different
product policies, expose different service contracts. Do not branch on
listener names in Hotfix.

Return a materialized `LakonaHttpResponse`. The host writes it to
`HttpResponse`. Keep `HttpContext`, streams, and writers in the host.
A Hotfix-defined lazy result or detached task could outlive its
generation. Streaming responses, server-sent events, and WebSocket
upgrades fall outside this request/response contract. Use client RPC
for callbacks, resume, and reliable push.

## Admission and Failure Mapping

The host tries to enter the distributed-work gate before reading the
request body. If admitted, it starts the listener deadline, reads the
bounded body, and only then acquires a Hotfix lease. It releases admission
on every exit path.

| Observation | Where to look |
| --- | --- |
| `404 Not Found` | No matching route on this listener. A handler can also choose 404 for a missing resource. |
| `413 Payload Too Large` | The declared or observed body length exceeds `MaximumBodyBytes`. The handler never runs. |
| `503 Service Unavailable` | Distributed admission is closed, for example during startup, shutdown, or loss of Membership authority. |
| `504 Gateway Timeout` | The listener deadline canceled work, the client was still connected, and the response had not started. |

Readiness directs traffic to a node. The dispatch path checks the
admission gate directly. [Management HTTP](configuration.md#management-http)
remains independent while that gate is closed.

The HTTP stack can reject a malformed request with `400 Bad Request`.
An authentication layer can return `401 Unauthorized`. Lakona's listener
configuration does not install an authentication scheme. A handler
chooses its own business rejection status and body. Unexpected unhandled
exceptions follow the host's HTTP error handling.

### Deadlines and Cancellation

The host links `LakonaHttpCall.CancellationToken` to the request abort
signal and the mandatory timeout. Pass it to I/O and observe it in
Hotfix work. The listener accepts
`RequestTimeoutSeconds` from 1 through 4,294,967, the largest whole-second
delay the cancellation timer supports. When the deadline expires, an unsent
business response is discarded, including its headers and body length. If
transmission already started, the host aborts the incomplete response. A client
disconnect does not produce a 504. Timing out does not roll back work that
the handler already committed.

A handler that ignores cancellation can hold the lease and delay retirement
past the deadline.

## Generation Semantics

### Hotfix-Owned Contracts and Stable Hosting

Declare the service name, HTTP method, route pattern, and handler in
`Server.Hotfix`. Callers consume the HTTP protocol directly. The stable
host uses the [Hotfix manifest](hotfix/architecture.md#contract-discovery)
to build the initial route table.

```text
initial Hotfix HTTP manifest
  -> stable ASP.NET endpoint slot
  -> one current Hotfix generation lease
  -> cached typed Hotfix handler
  -> stable response value
  -> ASP.NET response adapter
```

HTTP service and endpoint attributes, `LakonaHttpCall`, and `LakonaHttpResponse`
use the shared `Lakona.Game.Server` type identity, including in collectible
Hotfix generations. Runtime scanning recognizes the framework attribute types
and requires exact handler parameter and return types. Matching a full type
name from another assembly does not establish an HTTP contract.

An HTTP service needs at least one endpoint. Each handler is a public,
instance, non-generic method accepting exactly one `LakonaHttpCall` and
returning `ValueTask<LakonaHttpResponse>`. Public ordinary methods must
declare `[LakonaHttpEndpoint]`. Unannotated non-public helpers, property
and event accessors, and parameterless `void Dispose()` or
`ValueTask DisposeAsync()` cleanup methods add no routes. The compiler
checks every explicitly annotated method, including non-public, static,
generic, accessor, and cleanup methods.

During initial publication the host parses routes with ASP.NET Core and
resolves each inline policy through the host's `ParameterPolicyFactory`.
For a single listener and method, changing only parameter names does not
distinguish two matches. For example, `/jobs/{id}` conflicts with
`/jobs/{name}`, while `/jobs/list` retains literal priority over either.
Distinct constraints remain eligible for routing. Applications must ensure
their matches do not overlap at equal priority, particularly for custom
constraints whose behavior cannot be inferred from their declarations.

### What Can Change on Reload

The initial generation assigns deterministic internal endpoint slots.
Application code, configuration, logs, and external traffic need no
numeric method IDs. Validation and publication compare the effective
service names, methods, and route patterns case-insensitively.

| Change | Deployment consequence |
| --- | --- |
| Rename a C# handler or change its implementation | Reload if the typed signature and effective route manifest still match. |
| Add, remove, or change a service, HTTP method, or route on this node | Restart the process to build a new route table. |
| Change a body encoding, request schema, or response shape | Coordinate the protocol change with callers. Matching route keys cannot prove payload compatibility. |

A request that has acquired its `HotfixRuntimeSnapshotLease` keeps that
generation through the response write. A request still reading its body
at publication can acquire the new generation. Nested framework calls
use the active execution scope. Retirement waits for all HTTP, RPC,
lifecycle, timer, and Actor leases to drain.

### Rolling Updates

Activation is local to one process. Adjacent generations can coexist on
different nodes. Keep numeric IDs, cross-node DTOs, stable State, and
call semantics compatible during a rollout. Introduce compatible additions
first, roll them out, and remove obsolete behavior only after all callers
have migrated. The Actor owner makes the final mutation decision even if
the ingress node already runs newer code.

Compare `loadedVersion` and `buildTag` in each node's Hotfix status.
The in-process `HotfixSnapshot.LoadedAtUtc` records the load time. A
difference in Hotfix version alone does not select a route or reject a
compatible call. See
[Packaging and Deployment](deployment.md#three-node-rollout).

## Security and Isolation

The bind address, deployment network, reverse proxy, security groups,
and certificates determine who can reach each service. Lakona has no
public/internal classification or per-listener TLS, authentication,
trusted-forwarder, or concurrency settings. Configure public access
through a trusted edge. Keep protocol security and identity establishment
in stable infrastructure. Accept forwarded headers only from explicitly
trusted proxies.

Management and Application HTTP share the ASP.NET Core host. Their
routes are isolated by socket. An application listener never maps
Management endpoints. The complete `/_lakona` segment and its descendants
are reserved. A route available only on another socket returns 404 here.

## ASP.NET Core Host

`Lakona.Game.Server` references `Microsoft.AspNetCore.App` and uses
`WebApplication.CreateBuilder`, one root service provider, and one
Kestrel server. Kestrel handles HTTP parsing, protocol versions,
connection reuse, transport limits, TLS integration, and draining.
Lakona declares the sockets explicitly. Ambient ASP.NET URL settings
must not expose additional listeners. With both HTTP surfaces disabled,
the host opens no default HTTP socket.

### Startup and Shutdown

1. Validate runtime settings, configure the root graph, validate the initial
   Hotfix contracts, and run role-filtered `ComponentConfigureServices` hooks.
2. Build the provider and validate endpoint registrations before initializing
   serializers and stable resource factories. Activate the initial Hotfix
   generation, including component Start.
3. Start RPC listeners, join Membership, recover the Actor Directory,
   start Startup Actors, and complete HTTP listener startup. A listener
   bind failure fails startup.
4. Confirm Actor descriptors with admission closed. Once hosted startup
   succeeds, open admission at `ApplicationStarted` and mark the node Ready.

Shutdown marks the node unready and closes distributed admission before
listener shutdown. In-flight work drains. Actor shutdown precedes
component Stop in reverse recorded activation order. Generation cleanup
follows and root-owned resources are disposed last. See
[Hotfix Components](hotfix/components.md).

### Validation Requirements

Validation rejects empty or duplicate listener IDs, invalid bind
addresses or ports, nonpositive request limits, and conflicts between
wildcard, specific-address, and management bindings. Each listener must
select at least one named service. Duplicate or unknown service names,
invalid handler signatures, reserved routes, and duplicate method and
pattern pairs prevent startup. Later candidates must still match the
initial manifest.

Identify configuration problems by listener ID and stable service name.
Keep concrete request paths, route values, headers, payloads, payment
IDs, player IDs, and other unbounded business data out of validation
diagnostics.

### Management Router Upgrade

`Lakona.Game.Server 0.51.0` removed `LakonaHealthHttpRouter` and
`LakonaLocalAdminRouter`. Existing `ILakonaHealthHttpRoute` and
`ILakonaLocalAdminRoute` registrations still work. Test response content
directly on a handler if useful. Test routing and access policy through
ASP.NET Core. Expected Hotfix operation failures return structured
400 diagnostics. Unexpected handler exceptions follow the host's
500 error handling.
