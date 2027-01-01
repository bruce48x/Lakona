# Guardrails

Lakona guardrails validate runtime configuration and generated project shape
before a server starts. They enforce the current runtime and configuration
contracts.

## Ownership And Validation API

Guardrails check framework configuration. Application configuration and resource
initialization belong in `[ComponentStart]` in `Server.Hotfix`; a failed component startup
already prevents readiness and triggers cleanup. Guardrails do not expose a
custom rule registration mechanism or track which configuration provider supplied
a value.

`LakonaGameRuntimeValidator` reads `LakonaGameRuntimeOptions` directly. Its
optional `ClusterOptions` must agree with the runtime node identity. An identity
mismatch reports `LAKONA10002`; blank IDs report `LAKONA10001`. The optional
Hotfix assembly path selects the artifact to check. Startup and readiness use
the same built-in checks. Endpoint and service errors preserve the original
indexed configuration keys, including sparse indices. JSON arrays and
programmatic lists use zero-based positions.

Startup verifies the artifact selected during component registration. Hosted
readiness follows the currently published Hotfix assembly path, falling back
to the startup path before first publication or when no source path is
available. Validation, rejection and a pointer switch awaiting publication
leave the serving generation in charge. A publication with warnings switches
the check to the new file. If that file is missing, readiness returns HTTP 503
with `LAKONA10071` until it is restored or another generation is published.
This check alone does not fence distributed writes or verify restart and
rollback packages. Removing an obsolete generation has no effect on readiness.

Configuration checks run before component registration or resource factories.
The cluster listener accepts a TCP URI with an explicit port and no path,
credentials, query or fragment. Client TCP and KCP endpoints reject a nonempty
`Path` with `LAKONA10025`. Duplicate transports report `LAKONA10024` before
the host projects the endpoints into the cluster options.

Once the root registrations are complete, startup checks endpoint bindings
before creating serializers or initializing component resources. A missing
transport reports `LAKONA10020`. The host resolves the same wildcard and
exclusion rules as the RPC listener against the application binder catalog.
Invalid selections report `LAKONA10030` with their endpoint path. This step
constructs no binders and is not repeated on each readiness probe. A standalone
validator without host registrations checks known names and endpoint shape.

In a host, startup and readiness validate each endpoint's serializer profile
against the application's `RegisterEndpointSerializer` registrations. An
unregistered profile produces `LAKONA10028` at `Lakona:Endpoints:<index>:Serializer`.
The standalone parameterless validator recognizes the standard `json` and
`memorypack` names. Resolve the validator from the configured host's service
provider when checking application-specific profiles.

### Upgrade To Game.Server 0.50.0

This release removes `ILakonaGameValidationRule`, `LakonaGameResolved*`, and
`LakonaGameValueSource`; the rule classes in `Guardrails.Rules` become internal.
Consumers of those APIs must rebuild and migrate:

- Move custom rule logic and its DI registrations to the appropriate application
  component's startup checks. Throw a descriptive exception when startup must fail;
  the normal component readiness diagnostic reports the failure.
- Replace construction of resolved DTOs and injected rule lists with
  `new LakonaGameRuntimeValidator().Validate(runtimeOptions, clusterOptions,
  hotfixAssemblyPath)`. The last two arguments are optional; normal server
  startup supplies them automatically.
- Stop using resolved values for provider-source inspection; the framework does
  not offer that capability. Read application options for effective values.

`AddLakonaGameRuntimeValidation` still registers the built-in validator. Existing
framework diagnostic IDs, severities, repair hints, indexed configuration paths,
and the readiness HTTP response shape remain unchanged. Applications using only
the standard server entry point need no source changes.

## Readiness Scope

Readiness validation checks:

- node id and advertised endpoint shape
- endpoint transport, serializer, host, port, WebSocket path, active-connection
  capacity, pending-handshake capacity, and handshake deadline
- duplicate endpoint transports and duplicate RPC service names
- cluster endpoint URI
- blank and duplicate node roles
- heartbeat interval and timeout
- hotfix assembly source
- management admin listener exposure
- component and full framework startup state

Stable resource registration uses AddServices in App. Component Start initializes
business resources during first Hotfix activation, before listeners, Ready
publication and Startup Actors. Failure reverses successfully activated
components. Pending, failed and stopping states appear in the normal readiness
snapshot. See [Hotfix Components](./hotfix/components.md).

During descriptor preparation and hosted startup callbacks,
`/_lakona/health/ready` returns HTTP 503 and distributed admission stays closed.
The [cluster startup sequence](./cluster.md#startup-and-shutdown) describes when the
host can accept new work.

Once all configured RPC listeners are listening, a terminal failure in any one
of them makes the node NotReady with `LAKONA10154`. Check the affected endpoint
and the original exception in the server logs. A listener failure before this
point triggers startup rollback.

Run readiness validation through the health route on the management HTTP listener:

```bash
curl --fail-with-body --include http://127.0.0.1:20080/_lakona/health/ready
```

The endpoint returns JSON and uses HTTP 200 with `"status": "ready"` when ready,
or HTTP 503 with `"status": "not_ready"` when any guardrail diagnostic is fatal.
Treat only HTTP 200 as a successful readiness check. `--include` shows the HTTP
status; `--fail-with-body` makes HTTP 503 fail the command while preserving the
JSON diagnostics for investigation. In Windows PowerShell, invoke `curl.exe`
to avoid the PowerShell alias.

## Diagnostic IDs

All Lakona diagnostic codes use `LAKONA` followed by exactly five decimal
digits. The first digit identifies the owning area; the remaining four digits
identify the rule. IDs are globally unique across areas, remain stable once
assigned, and must not be reused for a different rule. Gaps are intentional;
reserved ranges do not imply that every ID is implemented.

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

### Migration from previous IDs

This release changes diagnostic identifiers, not rule behavior or severity.
Update `.editorconfig` diagnostic keys, `NoWarn`, `WarningsAsErrors`,
`WarningsNotAsErrors`, `#pragma warning`, `SuppressMessage`, rulesets, tests,
and monitoring filters that refer to the previous identifiers. Old IDs are
not emitted as aliases. Existing runtime health consumers must accept the new
codes when upgrading the server.

| Previous ID | New ID |
| --- | --- |
| `LAKONA001` through `LAKONA199` | Add 10000 to the numeric suffix |
| `LKNHOTFIXnnn` | Add 20000 to the numeric suffix: `LKNHOTFIX032` becomes `LAKONA20032` |
| `ULRPC001` through `ULRPC006` | `LAKONA30001` through `LAKONA30006` |
| `ULRPCGEN001` | `LAKONA40001` |
| `LTPLAN001` through `LTPLAN007` | `LAKONA50001` through `LAKONA50007` |

The Hotfix compiler extension ships with `Lakona.Game.Server`; the RPC
compiler extension ships with `Lakona.Rpc.Core`. Upgrade these packages and
rebuild consuming projects. Project plan codes ship through Lakona.Tool and
Lakona Hub. Keep configuration changes aligned with the package upgrade.

### Runtime Diagnostics Ranges

- `LAKONA10001-LAKONA10019`: node identity and common runtime shape
- `LAKONA10020-LAKONA10039`: endpoint transport and RPC service configuration
- `LAKONA10040-LAKONA10069`: cluster endpoint, membership, node discovery, and route directory
- `LAKONA10070-LAKONA10089`: hotfix source and reload readiness
- `LAKONA10090-LAKONA10099`: heartbeat timing and session resume policy.
  `LAKONA10093` rejects a nonpositive or unrepresentable resume deadline.
- `LAKONA10101-LAKONA10109`: node role configuration
- `LAKONA10130-LAKONA10149`: management admin exposure
- `LAKONA10150-LAKONA10159`: component and server lifecycle readiness

Explicit `Lakona:Cluster:SendTimeoutMilliseconds` produces warning
`LAKONA10044` at startup without blocking readiness. See the
[cluster budget migration](configuration.md#cluster).

## Component diagnostics

- `LAKONA20057`: component constructor dependency cycle (custom registration cannot override it).
- `LAKONA20061`: invalid component, ComponentConfigureServices/lifecycle hook, or component/State injection shape; unmarked custom App dependencies, opaque object injection, State wrappers, multiple storage locations (including primary-constructor capture), type-erased State storage or multiple owners.
- `LAKONA20062`: invalid stable State declaration, ordinary methods/computed properties/operators in State, or obvious execution references stored in State. Only actual IDisposable/IAsyncDisposable implementations may perform mechanical release.
- `LAKONA20063`: direct State access outside its class and owning component.
- `LAKONA20065` reports an RPC implementation that fails to satisfy the [required App contract](hotfix/service-binding.md#generated-binding).
- `LAKONA20066` reports a Hotfix module or hook that cannot be represented in the [contract manifest](hotfix/architecture.md#contract-discovery).
- `LAKONA20067` reports multiple directly referenced [Shared projects](hotfix/service-binding.md#generated-binding), missing or ambiguous ServerApp references, or invalid required service metadata.

Runtime candidate checks also enforce State registration/ownership, role filtering,
fixed component identity and compatible activation order. See
[Hotfix Components](./hotfix/components.md).

## Production Boundary

Production processes should fail before opening listeners when configuration is
ambiguous or unsafe. In particular:

- cluster endpoints must use the framework-owned TCP scheme; cluster formation
  and discovery use the shared [Membership Table](./cluster.md#membership-table)
- cluster peers must complete cluster protocol negotiation before RPC starts
- WebSocket endpoints require a path
- KCP and TCP endpoints must not use HTTP paths
- endpoint connection limits must be positive, pending handshakes cannot exceed
  active connections, and the handshake deadline must be positive
- node role entries must be non-empty and unique; Actor hosting follows
  [typed declarations and node roles](./configuration.md#node-roles-and-actor-hosting)
- management admin routes must remain loopback-only unless explicitly deployed on a trusted network
- every component must complete startup before the node publishes
  Ready or opens application listeners

## Generated Projects

Generated starter projects should keep `appsettings.json` compact. Derived
runtime state is shown by the readiness endpoint rather than copied into
generated configuration. When a generated project is split across nodes, use
`Lakona:Node:Roles`, Actor and optional component `[NodeRole]` declarations, `Lakona:Endpoints[]`, endpoint `RpcServices`, and
`Lakona:Cluster`; declare Startup Actor groups in
`HotfixStartup.ConfigureActors`. Exact key shapes and defaults belong to
[Configuration](./configuration.md).
