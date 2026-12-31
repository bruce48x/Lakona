# Guardrails

If a server fails to start, read the first configuration or component
error in its logs. Once the management listener is available, check
readiness before routing traffic to the node. Both paths run the same
built-in configuration checks. Readiness also reports the current state
of startup, listeners, and distributed work admission.

## Readiness Scope

Enable health routes on the [management listener](configuration.md#management-http).
With the default address, run the following probe.

```bash
curl --fail-with-body --include http://127.0.0.1:20080/_lakona/health/ready
```

| Response | Action |
| --- | --- |
| HTTP 200, `"status": "ready"` | The node passed its readiness checks. |
| HTTP 503, `"status": "not_ready"` | Keep traffic off this node. Inspect `diagnostics` for errors and repair hints. |
| No response | Check the process logs, bind address, health enablement, and loopback policy. |

Treat only HTTP 200 from `/_lakona/health/ready` as a successful readiness
check. `--include` prints the status. `--fail-with-body` preserves the JSON
body when HTTP 503 fails the command. In Windows PowerShell use `curl.exe`
to avoid the alias.

`/_lakona/health/live` reports that the process can answer a request.
The optional `/_lakona/health/cluster` reports a local Membership snapshot.
Neither checks whether the node can admit distributed work. See
[Membership, Admission, and Readiness](cluster.md#membership-admission-and-readiness).

### Interpreting a Failed Probe

The response includes `status`, `succeeded`, and `diagnostics`.
Each diagnostic contains `code`, `severity`, `message`, and `repair`.
Any error makes the probe fail. Check the configuration path in the
message, including array indexes. For example, `LAKONA10028` at
`Lakona:Endpoints:0:Serializer` points to the first endpoint's serializer
profile. Check the name and its `RegisterEndpointSerializer` registration.

| Code | What to check |
| --- | --- |
| `LAKONA10150` | Application components or framework startup are still pending. Wait for startup to finish. |
| `LAKONA10151` | A component failed to start. Restore its dependency and restart the server. |
| `LAKONA10152` | Shutdown has begun. Route new work elsewhere. |
| `LAKONA10153` | Distributed work admission is closed. Check the node's Membership state and table contact. |
| `LAKONA10154` | An RPC listener stopped accepting connections. Check the transport, address, and original exception in the logs. |

A listener failure before all configured RPC listeners start triggers
startup rollback. A terminal failure after they start makes the node
unready even when other listeners still accept connections.

## Ownership and Validation API

### Built-in Checks

`LakonaGameRuntimeValidator` validates `LakonaGameRuntimeOptions`
directly. It constructs indexed paths at each check and keeps no second
configuration model. The optional `ClusterOptions` supplies the effective
node ID. The optional Hotfix assembly path selects the startup artifact.
`AddLakonaGameRuntimeValidation` registers the built-in validator.

| Area | What the validator checks |
| --- | --- |
| Node | Nonempty ID and nonblank, unique roles |
| Client RPC | Known and unique transports, serializer profiles, host, port, duplicate bind addresses and RPC service names, WebSocket and KCP path rules |
| Connection limits | Positive active and pending limits, pending no greater than active, positive handshake deadline |
| Cluster | Absolute endpoint URI with a host and explicit port, distinct from client RPC ports |
| Heartbeat | Positive interval and timeout, with timeout at least as long as interval |
| Hotfix | Availability of the startup assembly |
| Management | Admin listener address when loopback is required |

Resolve the validator from the configured host's service provider to
check registered serializer profiles. A standalone
`new LakonaGameRuntimeValidator()` recognizes only `json` and `memorypack`.
The validator checks effective values. It does not track which
configuration provider supplied each value.

### Application Startup

Register stable application resources through `AddServices` in Server.App.
Validate application settings and initialize business resources in
`[ComponentStart]` in Server.Hotfix. Throw a descriptive exception if a
required dependency is unavailable. The framework has no public custom
rule registry.

Component startup runs during first Hotfix activation, before application
listeners, Startup Actors, and Ready publication. If it fails, Lakona
unwinds successfully activated components in reverse order. See
[Hotfix Components](hotfix/components.md).

### Generated Projects

Keep generated `appsettings.json` compact. Use readiness diagnostics to
inspect the effective runtime. When splitting a project across nodes,
configure `Lakona:Node:Roles`, `Lakona:Endpoints[]`, endpoint `RpcServices`,
and `Lakona:Cluster`. Declare Actor and optional component `[NodeRole]`
attributes in code. Register Startup Actor groups in
`HotfixStartup.ConfigureActors`. See [Configuration](configuration.md)
for key shapes and defaults.

### Production Boundary

Use TCP for the cluster endpoint. Nodes use the shared
[Membership Table](cluster.md#membership-table) and negotiate the cluster
protocol before decoding RPC payloads. URI validation alone cannot
establish peer compatibility.

Configure a WebSocket path and leave HTTP paths empty for KCP and TCP.
Keep management admin routes on loopback unless explicitly deploying
them on a trusted network. When admin routes require loopback, an
incompatible bind address produces `LAKONA10130`.

## Diagnostic IDs

Every Lakona diagnostic uses `LAKONA` followed by exactly five decimal
digits. The first digit identifies the owning area. The remaining four
identify the rule. Keep IDs globally unique and stable. Never reuse an ID
for a different rule. Reserved ranges can have gaps.

| Range | Owner |
| --- | --- |
| `LAKONA10000-LAKONA19999` | Runtime configuration and readiness |
| `LAKONA20000-LAKONA29999` | Hotfix analyzers and generators |
| `LAKONA30000-LAKONA39999` | RPC contract analyzer |
| `LAKONA40000-LAKONA49999` | RPC source generator |
| `LAKONA50000-LAKONA59999` | Project generation plan validation |

Other leading digits are reserved. Diagnostic severity is independent of its
ID. Allocate new rules within their owner's range and check for collisions.

The optional Web generator reports `LAKONA41001` for contracts it cannot expose to the [browser client](tool/web-client.md).

### Runtime Diagnostics Ranges

| Range | Area |
| --- | --- |
| `LAKONA10001-LAKONA10019` | Node identity and common runtime shape |
| `LAKONA10020-LAKONA10039` | Endpoint transport and RPC service configuration |
| `LAKONA10040-LAKONA10069` | Cluster endpoint, Membership, node discovery, and route directory |
| `LAKONA10070-LAKONA10089` | Hotfix source and reload readiness |
| `LAKONA10090-LAKONA10099` | Heartbeat policy |
| `LAKONA10101-LAKONA10109` | Node role configuration |
| `LAKONA10130-LAKONA10149` | Management admin exposure |
| `LAKONA10150-LAKONA10159` | Component and server lifecycle readiness |

### Component Diagnostics

| Code | What to inspect |
| --- | --- |
| `LAKONA20057` | A cycle in component constructor dependencies. Custom registration cannot override it. |
| `LAKONA20061` | Component shape, `ComponentConfigureServices`, lifecycle hooks, and State injection. Check unmarked custom App dependencies, opaque objects, State wrappers, multiple owners, type erasure, and duplicate storage including primary-constructor capture. |
| `LAKONA20062` | Stable State declaration. Remove ordinary methods, computed properties, operators, and stored execution references. Only actual `IDisposable` or `IAsyncDisposable` implementations may perform mechanical release. |
| `LAKONA20063` | Access to State outside the State class and its owning component. |

Runtime candidate checks also enforce State registration/ownership, role filtering,
fixed component identity and compatible activation order. See
[Hotfix Components](./hotfix/components.md).

### Generated Contract Diagnostics

- `LAKONA20065` reports an RPC implementation that fails to satisfy the [required App contract](hotfix/service-binding.md#generated-binding).
- `LAKONA20066` reports a Hotfix module or hook that cannot be represented in the [contract manifest](hotfix/architecture.md#contract-discovery).
- `LAKONA20067` reports multiple directly referenced [Shared projects](hotfix/service-binding.md#generated-binding), missing or ambiguous ServerApp references, or invalid required service metadata.

## Upgrade Notes

### Upgrade to Game.Server 0.50.0

Game.Server 0.50.0 removed `ILakonaGameValidationRule`, `LakonaGameResolved*`,
and `LakonaGameValueSource` and made the `Guardrails.Rules` classes
internal. Consumers of those APIs must rebuild and migrate.

- Move custom rule logic and its DI registrations to the appropriate application
  component's startup checks. Throw a descriptive exception when startup must fail.
  The normal component readiness diagnostic reports the failure.
- Replace construction of resolved DTOs and injected rule lists with
  `new LakonaGameRuntimeValidator().Validate(runtimeOptions, clusterOptions,
  hotfixAssemblyPath)`. The last two arguments are optional. Normal server
  startup supplies them automatically.
- Stop using resolved values for provider-source inspection. Read application options for effective values.

`AddLakonaGameRuntimeValidation` still registers the built-in validator. Existing
framework diagnostic IDs, severities, repair hints, indexed configuration paths,
and the readiness HTTP response shape remain unchanged. Applications using only
the standard server entry point need no source changes.

### Migration from Previous IDs

The switch to five-digit IDs preserves rule behavior and severity.
Update `.editorconfig` diagnostic keys, `NoWarn`, `WarningsAsErrors`,
`WarningsNotAsErrors`, `#pragma warning`, `SuppressMessage`, rulesets, tests,
and monitoring filters that refer to the previous identifiers. Old IDs are
not emitted as aliases. Existing runtime health consumers must accept the new
codes when upgrading the server.

| Previous ID | New ID |
| --- | --- |
| `LAKONA001` through `LAKONA199` | Add 10000 to the numeric suffix |
| `LKNHOTFIXnnn` | Add 20000 to the numeric suffix. `LKNHOTFIX032` becomes `LAKONA20032` |
| `ULRPC001` through `ULRPC006` | `LAKONA30001` through `LAKONA30006` |
| `ULRPCGEN001` | `LAKONA40001` |
| `LTPLAN001` through `LTPLAN007` | `LAKONA50001` through `LAKONA50007` |

The Hotfix compiler extension ships with `Lakona.Game.Server`. The RPC
compiler extension ships with `Lakona.Rpc.Core`. Upgrade these packages and
rebuild consuming projects. Project plan codes ship through Lakona.Tool and
Lakona Hub. Keep configuration changes aligned with the package upgrade.
