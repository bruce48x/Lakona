# Configuration

Lakona runtime configuration is bound from the `Lakona` root. The runtime model
is node, endpoints, actor hosting, cluster infrastructure,
heartbeat, hotfix, and observability.

Application HTTP and Management HTTP are both hosted by the root ASP.NET Core
application. Application listeners are explicit and never alter the existing
client RPC endpoint configuration.

## Root Shape

```json
{
  "Lakona": {
    "Node": {
      "Id": "dev-1",
      "Roles": [ "gateway", "data", "battle" ]
    },
    "Logging": {
      "Rpc": { "IncludePayload": false },
      "ClusterRpc": { "IncludePayload": false }
    },
    "Endpoints": [
      {
        "Transport": "websocket",
        "Serializer": "memorypack",
        "Host": "127.0.0.1",
        "Port": 20000,
        "Path": "/ws",
        "ReliablePush": true,
        "ConnectionLimits": {
          "MaxActiveConnections": 10000,
          "MaxPendingHandshakes": 1000,
          "HandshakeTimeout": "00:00:10"
        },
        "RpcServices": [ "login", "player" ]
      }
    ],
    "Cluster": {
      "Endpoint": "tcp://127.0.0.1:21001",
      "Membership": {
        "Provider": "Memory"
      }
    },
    "Notifications": {
      "BatchWindowMilliseconds": 0,
      "MaximumBatchSize": 256,
      "MaximumBatchBytes": 262144,
      "MaximumPendingPerSession": 256,
      "MaximumPendingPerProcess": 65536
    },
    "Timers": {
      "MaxActiveTimers": 65536
    }
  }
}
```

## Environment Variables

.NET configuration supports arrays with numeric keys and JSON string values.
Lakona accepts both forms for arrays:

```bash
Lakona__Node__Roles__0=data
Lakona__Node__Roles__1=battle
```

```bash
Lakona__Node__Roles='["data","battle"]'
```

Use JSON string arrays in Docker Compose when compact values are easier to read:

```yaml
environment:
  Lakona__Node__Id: data-1
  Lakona__Node__Roles: '["data"]'
  Lakona__Cluster__Endpoint: tcp://0.0.0.0:21001
```

## Endpoints

`Lakona:Endpoints[]` declares client-facing RPC listeners. Each endpoint owns
its transport, serializer, bind host, advertised host, port, path, and exposed
RPC services. Endpoint serializers are separate from cluster RPC composition.
Every configured transport and serializer name must be registered by the host
composition root. Generated projects register only the implementations selected
at project creation, so changing a name also requires adding the corresponding
package reference and startup registration.

An endpoint with `"RpcServices": ["*"]` binds every application RPC service in
the host's binder catalog, including services added in a later build. The
wildcard must be the only entry. Use a list of service names to expose a
subset. Omitting `RpcServices` or supplying `[]` exposes no application RPCs.
Framework RPCs such as the Game Handshake remain available on the listener.
Each endpoint selects its services independently.

`ExcludeRpcServices` removes named services from that endpoint's wildcard or
explicit selection. Names are case-insensitive. Each exclusion must name a
registered service and appear only once. A typo such as `batle` fails startup
and identifies the endpoint and the offending name.

For example, these listeners expose `battle` over KCP. WebSocket picks up
every other catalog service, including new services added in later builds.

```json
{
  "Lakona": {
    "Endpoints": [
      {
        "Transport": "websocket", "Serializer": "memorypack",
        "Host": "127.0.0.1", "Port": 20000, "Path": "/ws",
        "RpcServices": ["*"], "ExcludeRpcServices": ["battle"]
      },
      {
        "Transport": "kcp", "Serializer": "memorypack",
        "Host": "127.0.0.1", "Port": 20001,
        "RpcServices": ["battle"]
      }
    ]
  }
}
```

KCP protocol tuning is configured through the transport package's
`KcpTransportOptions`, passed to `KcpTransport` on the client and
`KcpConnectionAcceptor` in the server's `RegisterEndpointTransport` factory.
The options are copied when the transport/listener is constructed. They are not
additional automatic fields of `Lakona:Endpoints[]`; applications that load
them from configuration bind their own options section and pass that object
to the factory. See [KCP tuning](rpc/transport-contract.md#kcp) for defaults,
accepted ranges and the distinction between protocol windows and send budgets.

`Serializer` names a wire profile. Use `RegisterEndpointSerializer(name, factory)`
in the application host on every node that may send notifications to sessions
using that profile, including business nodes with an empty `Endpoints` array.
The host creates one serializer per registration and shares it across concurrent
calls. Profile lookup ignores case and surrounding whitespace. For example, a
gateway and a worker can both register `inventory-json-v2` with a factory that
supplies the same `JsonSerializerOptions` and application converters. The
gateway selects `"Serializer": "inventory-json-v2"` on its client endpoint.

Returning a serializer from the factory transfers its disposal ownership to that
host. Do not return an instance whose disposal belongs to another container or
host. Multiple profile names may return the same instance within one host; cleanup
deduplicates by object reference, not value equality. The host records ownership
as each factory returns, so a later factory failure or null result does not orphan
earlier instances: failed host construction disposes them with the container.

Dispose the host asynchronously when a serializer implements only
`IAsyncDisposable`. Async disposal prefers `DisposeAsync` and falls back to
`IDisposable.Dispose`; synchronous disposal uses `Dispose` and rejects async-only
instances with an instruction to use async disposal. Cleanup attempts every owned
instance even if one throws, then reports the collected errors. Repeated cleanup
does not invoke an instance twice. `EndpointSerializerLifetimeTests` and the public
host tests in `BootstrapperLifecycleTests` cover these ownership boundaries.

Deploy all nodes from the same application build. A profile name must identify
the same payload encoding, converter behavior and options across those nodes
and the corresponding clients. Give a wire-incompatible configuration a new
profile name. A node can resolve only its registered profiles.

The endpoint's effect on Game Session recovery is defined in
[Session Lifecycle](./session.md#reliable-push-and-resume).

`ReliablePush` is an explicit endpoint opt-in. It defaults to `false`; only
`"ReliablePush": true` retains a bounded history of callback commands for replay
across RPC connections. Transport choice does not imply this policy.

`ConnectionLimits` bounds the RPC Sessions owned by that endpoint:

- `MaxActiveConnections` is the hard limit for all active RPC connections and
  defaults to `10000`. The RPC host rejects and closes a newly accepted
  transport before creating a Session when this budget is full.
- `MaxPendingHandshakes` is the subset allowed to remain connected before the
  Game Handshake completes and defaults to `1000`. It must be positive and no
  greater than `MaxActiveConnections`.
- `HandshakeTimeout` is the exact interval from RPC Session admission to a
  successful Game Handshake and defaults to `00:00:10`. Expiry cancels the RPC
  Session, releases the pending-handshake slot immediately, and releases the
  active-connection slot after Session cleanup. Use a positive `TimeSpan`.
  Long intervals are scheduled in bounded segments against one monotonic
  deadline. If the initial timer cannot be scheduled, admission fails and the
  pending slot becomes available again. A delayed timer callback cannot
  extend the handshake window. A later timer scheduling failure closes the
  pending connection. Timeout logging and cancellation callbacks cannot
  prevent the slot from being released or the Session from being cancelled.

Completing the Game Handshake releases only the pending-handshake budget. The
connection keeps its active-connection slot until its RPC Session ends. These
limits are per endpoint, so control WebSocket and realtime KCP listeners can
use different capacities. `HandshakeTimeout` is not a maximum lifetime for an
established connection, and `MaxPendingAcceptedConnections` is a separate RPC
acceptor queue bound rather than an active-connection limit.

## Application HTTP

Application HTTP adds a separate `Lakona:Http:Listeners[]` collection without
renaming or changing `Lakona:Endpoints[]`. Each listener owns an
operator-facing id, bind address, request limits, and the generated HTTP service
contracts exposed on that socket.

For example, one process may expose an internal operations service and a public
payment-notification service independently:

```json
{
  "Lakona": {
    "Http": {
      "Listeners": [
        {
          "Id": "operations",
          "Host": "10.0.0.10",
          "Port": 21000,
          "Services": [ "operations" ],
          "MaximumBodyBytes": 1048576,
          "RequestTimeoutSeconds": 30
        },
        {
          "Id": "payments",
          "Host": "0.0.0.0",
          "Port": 21001,
          "Services": [ "payment-webhooks" ],
          "MaximumBodyBytes": 262144,
          "RequestTimeoutSeconds": 15
        }
      ]
    }
  }
}
```

Application HTTP listeners are business ingress. They use the distributed-work
admission gate and dispatch all product behavior through the current Hotfix
generation. They never expose `/_lakona/**` or inherit Game Session semantics.
The bind address and deployment network determine exposure; Lakona does not
attach a passive public/internal classification to a listener.
The complete contract is documented in
[Application HTTP](./http.md).

## Heartbeat

`Lakona:Heartbeat:Interval` (default `00:00:15`) and
`Lakona:Heartbeat:Timeout` (default `00:00:45`) define the Game client heartbeat
policy. Both must be positive, and Timeout must not be shorter than Interval.
Both settings and the positive session resume window must fit a UTC deadline.
Long durations are supported beyond a single platform timer interval. C#
clients split long native waits against one total budget and round fractional
milliseconds up when scheduling native timers. Replace unbounded sentinel
values such as `TimeSpan.MaxValue` with finite durations before upgrading.
The server sends the policy in each handshake, including reconnects; Game
clients have no separate RPC KeepAlive configuration. The interval is the delay
before the next heartbeat, and the timeout bounds the heartbeat call, including
response dispatch on the client's synchronization context. See
[Framework Heartbeat](session.md#framework-heartbeat) for pause and recovery
semantics. These settings do not configure cluster membership heartbeats.

## Session Resume

`Lakona:Sessions:ResumeWindowSeconds` controls how long a disconnected Game
Session may resume and defaults to 60 seconds. The server captures an exact
deadline at disconnect and sends the effective window in `GameServerHello`.
The same window bounds offline replay eligibility, client-session route
availability, and retained terminal recovery outcomes. Cleanup interval only
controls physical scanning and cannot extend an exact recovery deadline.

Session cleanup is always active in the default game-server composition so
expired disconnected and retained-terminal records cannot accumulate for the
process lifetime. `Lakona:Sessions:Cleanup:IntervalSeconds` controls the scan
interval and defaults to 30 seconds. There is no cleanup enable/disable switch.

Automatic Game Session recovery has no separate switch. Once a Game Session
exists, the generated client retries the same endpoint within this window using
a framework-only opaque ticket. `ReliablePush` only selects whether callback
commands produced during the interruption are retained and replayed.

`Lakona:ReliablePush:MaxPendingPerSession` bounds the number of recent
records retained per Game Session and defaults to 256.
`MaxPendingBytesPerSession` defaults to 134217728 (128 MiB) and
`MaxPendingBytesPerProcess` to 536870912 (512 MiB). All limits must be
positive. These legacy key names now describe replay history. The process
budget is shared across streams.

The full host resolves `ReliablePushOptions` from the same bound runtime options
used for validation. Standalone `AddLakonaGameServerReliablePush(configuration)`
uses the same three integer keys. Its optional configuration callback can
override valid limits before registration. The first registration wins when
the full host is added later. In that case the runtime options still describe
the configuration file and the registered `ReliablePushOptions` are effective.
The replay buffer captures these limits when constructed. Changing the options
object afterwards cannot resize existing history.

A full window evicts the oldest records first. Active delivery and replay
keep their bytes charged until they finish. When a new record cannot fit,
the gateway advances that stream's replay floor and still attempts live
delivery. A reconnect that needs an unavailable sequence receives
`StateRefreshRequired`. The [producer queue](#notifications) has separate
admission limits. Enlarging replay history does not relieve backpressure.

## Hotfix Development Reload

`Lakona:Hotfix:DebugWatcher` controls the local-development watcher that
rebuilds and reloads the current Hotfix output through `reload.signal`. Its
runtime default is `Off`; generated local projects explicitly set it to `On`.
Full server packages use `Off` in their staged configuration and reject an
override that enables the watcher. Use the installation and activation flow in
[Packaging and Deployment](./deployment.md#hotfix-installation-and-activation).

## Cluster

`Lakona:Cluster` declares node-to-node infrastructure:

- `Endpoint`: local advertised TCP endpoint used by other game-server nodes.
- `SendTimeoutMilliseconds` is a legacy positive integer projected onto
  `ClusterOptions` for custom consumers (default `3000`). Explicit settings
  produce warning `LAKONA10044`. Built-in calls do not use this value.
- `Membership`: shared-membership provider and failure-detection settings.

The built-in connection factory shares a five-second establishment budget
across TCP connection and RPC negotiation. A caller may stop waiting earlier
without canceling a shared attempt. Configure `Membership:ProbeTimeoutSeconds`
for probes. Remote Actor calls carry the invocation's remaining lifetime.
Other sends use the owning operation's cancellation and RPC policy. Cancellation
does not establish that a remote operation stopped. To migrate, move custom
uses of the legacy key to an application option, then remove the key.

Use `Lakona:Node:Id` for membership, routing and diagnostics. The legacy
`Lakona:Cluster:NodeId` key alone now sets the same process identity. If both
are present they must match exactly, including case. Remove blank keys and
migrate any conflicting deployment to the ID that owns its membership slot
before upgrading. Omitting both preserves the development default `dev-1`.
Advertised endpoint overrides affect the low-level projection only and do
not change the cluster RPC listener.

`Lakona:Node:Id` must identify one logical process slot and must be unique among
simultaneously running nodes. A restarted process gets a new process
incarnation and a higher generation allocated by the shared table. That
generation atomically replaces and fences the old row with the same stable id
without relying on machine-clock order.

The default Membership provider is `Memory`, which is intentionally limited to
one process. A PostgreSQL deployment references
`Lakona.Game.Clustering.Postgres`, registers it in Server.App, and gives every
node the same membership connection string:

```csharp
using Lakona.Game.Clustering.Postgres;

server.AddServices(static (services, configuration) =>
    services.AddLakonaPostgresClustering(configuration));
```

The configuration then selects that registered Adapter:

```json
{
  "ConnectionStrings": {
    "LakonaClusterPostgres": "Host=postgres;Database=lakona;Username=lakona;Password=change-me"
  },
  "Lakona": {
    "Cluster": {
      "Endpoint": "tcp://server-1:21001",
      "Membership": {
        "Provider": "Postgres",
        "ConnectionStringName": "LakonaClusterPostgres"
      }
    }
  }
}
```

The connection string above is a runtime credential. It needs `USAGE` on the
target PostgreSQL schema and `SELECT`, `INSERT`, `UPDATE`, and `DELETE` on the
two Lakona Membership tables; it must not own the schema or have DDL rights.
Before starting or upgrading a cluster, stop all nodes and execute the single
`database/postgresql/membership.sql` shipped in
`Lakona.Game.Clustering.Postgres` with a separate deployment account. The SQL
installs or checks the current schema in one transaction. A node does not create or migrate tables and
fails startup immediately when that step was missed. See
[Membership Table](cluster.md#membership-table) for the rollout order and
example grants.

To use Redis instead, reference `Lakona.Game.Clustering.Redis`, call
`AddLakonaRedisClustering(configuration)` after `AddLakonaGameServer`, and set:

```json
{
  "ConnectionStrings": {
    "LakonaClusterRedis": "redis:6379,abortConnect=false"
  },
  "Lakona": {
    "Cluster": {
      "Membership": {
        "Provider": "Redis",
        "ConnectionStringName": "LakonaClusterRedis",
        "Redis": {
          "Key": "lakona:{membership}:table"
        }
      }
    }
  }
}
```

The hash tag inside `{...}` is required for Redis Cluster. The key has no TTL
and must run on non-evicting, durable, highly available Redis infrastructure;
Membership metadata is control-plane state rather than an application cache.

For MySQL 8, reference `Lakona.Game.Clustering.MySql`, call
`AddLakonaMySqlClustering(configuration)`, set `Provider` to `MySql`, and point
`ConnectionStringName` at the runtime MySQL connection. Before startup, a
deployment account must apply the package's single
`database/mysql/membership.sql` file. The game-server account receives data
permissions on the two Membership tables, never DDL or database ownership.

One Membership database, relational schema, or Redis key belongs to exactly one
Lakona environment. Development, staging, blue/green deployments, regions, and
separate games use separate storage instead of logical cluster or service ids
inside Lakona. Application business storage may still be shared when the
application deliberately designs for it; the Membership Table may not.

Membership settings and defaults:

| Setting | Default | Meaning |
| --- | ---: | --- |
| `Provider` | `Memory` | Registered Membership Adapter name; built-in `Memory` is for one local process. |
| `ConnectionStringName` | `LakonaClusterPostgres` | Name under `ConnectionStrings` passed to the selected Adapter. |
| `Redis:Key` | `lakona:{membership}:table` | Redis Adapter hash key. It must contain a Redis Cluster hash tag. |
| `TableRefreshSeconds` | `5` | Interval for reading a newer committed table view. |
| `IAmAliveSeconds` | `30` | Table heartbeat interval and independent, monotonic table-contact safety window. Expiry permanently closes admission and cancels membership operations, even while a request is pending. Must exceed `TableRefreshSeconds`. |
| `AllowedIAmAliveMissSeconds` | `600` | Age after which a network-unreachable Active row can be cleared during startup. |
| `DefunctEntryRetentionSeconds` | `604800` | How long Dead incarnation rows are retained for diagnosis before cleanup. |
| `DefunctEntryCleanupIntervalSeconds` | `3600` | Interval between bounded cleanup passes. |
| `DefunctEntryCleanupBatchSize` | `1000` | Maximum Dead rows removed by one cleanup pass. |
| `ProbeIntervalSeconds` | `10` | Interval between network-probe rounds. |
| `ProbeTimeoutSeconds` | `2` | Direct-probe budget T; indirect RPC allows 2T and forwards T to the helper. |
| `FailedProbesBeforeSuspect` | `3` | Failed rounds before committing a suspicion vote. |
| `MonitoredNodes` | `3` | Successors each Active node monitors on the hash ring. |
| `IndirectProbes` | `2` | Other nodes asked to verify a failed direct probe. |
| `VotesForDeath` | `2` | Desired distinct votes before a member becomes Dead, capped for small clusters. |
| `SuspectVoteLifetimeSeconds` | `180` | Age after which a suspicion vote no longer counts. |

The cluster transport and serializer are framework-owned rather than
configuration choices. `Lakona.Game.Server` always uses TCP and MemoryPack for
node-to-node RPC. The URI scheme of `Lakona:Cluster:Endpoint` must therefore be
`tcp`. Nodes complete the framework-owned
[cluster protocol negotiation](./cluster.md#cluster-rpc-composition) before any
RPC payload is decoded, so incompatible package generations fail as connections
instead of corrupting cluster messages.

Formation, membership, fencing, and routing behavior belong to
[Cluster](./cluster.md#formation-admission-and-identity-conflicts).

The Membership Table stores framework metadata only. Application databases
remain under application-owned configuration roots and do not have to share a
connection with cluster membership.

## Notifications

`Lakona:Notifications` configures synchronous producer admission and remote
gateway/session batching (each batch contains one exact gateway incarnation
and one `GameSessionKey`):

- `BatchWindowMilliseconds`: maximum additional remote batching wait, default
  `0` (immediate flush). Set `10` explicitly to retain the previous delay. A
  positive window can only combine concurrent dispatches for one session.
- `MaximumBatchSize`: maximum commands in one remote batch; default `256`.
- `MaximumBatchBytes`: approximate serialized byte threshold for combining small
  notifications; default `262144`. A larger individual notification is immediately
  sent as a singleton batch. Final encoded RPC envelopes remain limited to 64 MiB,
  including routing, serializer and RPC overhead.
- `MaximumPendingPerSession`: producer queue budget for one session; default
  `256`.
- `MaximumPendingPerProcess`: total producer queue budget; default `65536`.

- `MaximumPendingBytesPerSession`: retained encoded notification budget per
  session; default `134217728` (128 MiB).
- `MaximumPendingBytesPerProcess`: retained encoded notification budget per
  process; default `536870912` (512 MiB).

Byte limits must be positive. The producer's encoded-command queue and the remote
batch dispatcher each enforce these budgets for their own retained work, including
in-flight batches. They count payload/metadata buffers with a conservative routing
and record allowance; these are not exact managed-heap measurements. Typed DTOs
waiting for serialization remain governed by the existing command-count limits.
Exhaustion returns `Backpressure` at that admission boundary; an already accepted
typed notification can fail later during encoding or remote admission. Caller
cancellation does not withdraw an admitted remote batch or release its bytes early.
Dispatcher shutdown cancels and joins in-flight work and fails unsent batches.
Batching never coalesces or overwrites accepted business notifications.

## Node Roles And Actor Hosting

`Lakona:Node:Roles` describes what this process is for, such as `gateway`,
`data`, or `battle`. Every stable Actor declares exactly one role in Server.App.
Hotfix components may declare one role; without a role they run on every node.
Component filtering precedes construction and also filters its optional
ComponentConfigureServices before root Build, so non-data nodes need no
data-resource configuration. State remains a stable data/resource holder.
See [Hotfix Components](./hotfix/components.md).

For an Actor:

```csharp
[NodeRole("battle")]
public sealed class RoomActor : Actor<RoomId> { }
```

An Actor can run locally only when its role appears in this node's role list.
Startup service groups remain code declarations through
`RegisterStartup<TActor,TKey>(selector)`; each eligible node starts one local
replica and advertises it only after `[ActorStart]` succeeds.

Actor placement and Startup selection policy belong in code. Per-node
configuration only declares the process roles. Concrete Actor-host descriptors
are derived and published by Lakona.

## Timers

`Lakona:Timers:MaxActiveTimers` is the process-wide budget for framework-owned
Hotfix timers and defaults to `65536`. Creating another timer when the budget is
full fails immediately; the framework does not queue, retry, or evict an
existing business timer. Destroyed heap entries are compacted amortized after
they materially outnumber live registrations, without a background cleanup
loop.

The budget covers Actor timers across all activations. Cancellation stops
future delivery immediately, but an in-flight callback retains its capacity slot
until it actually returns. Queue saturation delays admitted timers rather than
discarding them. See [timer semantics](actor.md#timers).

The `Lakona.Game.Timer` meter reports `lakona.game.timer.active`,
`lakona.game.timer.heap.entries`, `lakona.game.timer.heap.stale`, and
`lakona.game.timer.capacity.rejected` without Timer ids or other high-cardinality
tags.

## Logging

Lakona does not define a private observability configuration section.
Provider ownership, runtime integration points, front-end and back-end setup,
and replacement examples for Console, Serilog, NLog, and custom providers are
defined by [Logging](./logging.md).

## Validation

Missing boolean, integer, and seconds settings use their documented defaults.
Explicit malformed values (including empty strings and non-finite seconds)
fail startup with the full configuration path instead of silently using a default.
String arrays such as node roles and service selections accept either indexed
children or a JSON array scalar. When both representations exist, the scalar
replaces all indexed children; `[]` explicitly clears the array. Remove the
scalar before switching back to indexed configuration.

`Lakona:Endpoints` and `Lakona:Http:Listeners` use this same replacement rule.
Each entry must be an object. A blank environment override, malformed JSON, null item,
null listener field or null service name fails binding with its path. Remove a
blank scalar to inherit indexed children, or supply `[]` to remove them.
The built-in .NET JSON providers represent a native empty array and an empty
string with the same value. At these array keys both clear the list. Use
`[]` in JSON files to make the intent explicit.
Omitting an application HTTP listener's `Host` selects `127.0.0.1` in both
forms. Set it explicitly to listen on another interface. A blank host is
invalid.

The built-in configuration checks and readiness diagnostics are described in
[Guardrails](./guardrails.md#readiness-scope). Actor hosting is derived from
typed declarations and [node roles](#node-roles-and-actor-hosting); it is not a
separate list of configured Actor hosts.
The shared management HTTP listener is configured independently from the routes
it serves:

```json
{
  "Lakona": {
    "Management": {
      "Http": {
        "Host": "127.0.0.1",
        "Port": 20080
      },
      "Admin": {
        "Enabled": true,
        "RequireLoopback": true
      }
    },
    "Health": {
      "Enabled": true,
      "RequireLoopback": true
    }
  }
}
```

`Lakona:Management:Http` owns the shared listener address. `Lakona:Health` and
`Lakona:Management:Admin` independently own route enablement and access
policy. Request the ready endpoint from a live process:

```bash
curl http://127.0.0.1:20080/_lakona/health/ready
```

The framework emits `Lakona server started successfully. NodeId={NodeId}. LakonaBuildTag={LakonaBuildTag}.` only
after Startup replicas and lifecycle callbacks complete, cluster registration
succeeds, and every enabled RPC, cluster, and management listener has bound
successfully. Health and admin routes share that listener rather than
opening separate ports.

`Lakona:Health:ClusterDiagnosticsEnabled` defaults to `false`. When explicitly
enabled it adds `GET /_lakona/health/cluster` to the existing health listener;
it remains subject to `RequireLoopback`. Its `cluster`, `view`, and member
`state` values are the local committed membership snapshot only. HTTP 200 does
not prove current quorum, distributed admission, or application readiness.

The validation boundary should report configuration problems before runtime
listeners are opened. The runtime readiness contract belongs to
[Guardrails](./guardrails.md).
