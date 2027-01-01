# Configuration

A server reads the `Lakona` section at startup. Start with the roles this
process can host and the listeners it needs. Code in Server.App registers
transports, serializers, and Membership providers. Configuration selects
among those registrations for this deployment.

| What do you need to configure? | Keys under `Lakona` |
| --- | --- |
| Give the process an identity and select its work | [Node](#node-roles-and-actor-hosting) |
| Expose client RPC services | [Endpoints](#endpoints) |
| Route HTTP requests to Hotfix services | [Http:Listeners](#application-http) |
| Probe readiness or run local admin operations | [Management:Http, Health, Management:Admin](#management-http) |
| Detect a lost connection and allow recovery | [Heartbeat](#heartbeat), [Sessions](#session-resume) |
| Limit queued sends or retain notifications for replay | [Notifications](#notifications), [ReliablePush](#replay-history) |
| Join other processes and detect node failures | [Cluster](#cluster) |
| Set timer capacity, reload policy, or diagnostic detail | [Timers](#timers), [Hotfix](#hotfix-development-reload), [Logging](#logging) |

## Root Shape

This example runs one process with a WebSocket endpoint, two registered
application services, and in-memory Membership. It opts into reliable
delivery. The capacities shown are defaults. Choose the roles and service
names declared by your own project.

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

Use double underscores between segments of a .NET configuration key.
You can set a string array with indexed entries or replace the whole
array with a JSON string. These examples set the same two roles in an
otherwise empty configuration.

```bash
Lakona__Node__Roles__0=data
Lakona__Node__Roles__1=battle
```

```bash
Lakona__Node__Roles='["data","battle"]'
```

A JSON array scalar takes precedence over **all** indexed children.
Use `[]` to clear the array. Remove the scalar before switching back
to indexed entries. This also applies to RPC service selections.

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

In Docker Compose, advertise an address the other nodes can reach.
Here `data-1` is the service's resolvable name.

```yaml
environment:
  Lakona__Node__Id: data-1
  Lakona__Node__Roles: '["data"]'
  Lakona__Cluster__Endpoint: tcp://data-1:21001
```

## Node Roles and Actor Hosting

`Lakona:Node:Id` must identify one logical process slot and must be unique among
simultaneously running nodes. A restarted process gets a new process
incarnation and a higher generation allocated by the shared table. That
generation atomically replaces and fences the old row with the same stable id
without relying on machine-clock order.

`Lakona:Node:Roles` lists the roles this process can host, for example
`gateway`, `data`, or `battle`. Lakona trims roles and converts them
to lowercase. Each normalized name must be unique, start with an ASCII
letter, and contain at most 64 ASCII letters, digits, or hyphens.

Every stable Actor declares exactly one role in Server.App. This Actor
can run locally only on a node whose role list includes `battle`.

```csharp
[NodeRole("battle")]
public sealed class RoomActor : Actor<RoomId> { }
```

Lakona derives and publishes the Actor hosts. Declare placement and
[Startup Actor](actor.md#startup-actors) groups in code. Use
`RegisterStartup<TActor, TKey>()` for the default selector or
`RegisterStartup<TActor, TKey>(selector)` for a custom policy. Each
eligible node advertises its local replica after `[ActorStart]` succeeds.
See [Startup Actor affinity](cluster.md#startup-actor-affinity).

A [Hotfix component](hotfix/components.md) can declare one role or run
on every node. The role filter applies to both `ComponentConfigureServices`
before the root provider is built and component construction. A node
without the `data` role therefore needs no resources used exclusively
by a data component. Its State remains a stable data or resource holder.

## Endpoints

`Lakona:Endpoints[]` declares client-facing RPC listeners. Each endpoint owns
its transport, serializer, bind host, advertised host, port, path, and exposed
RPC services. Endpoint serializers are separate from cluster RPC composition.
Every configured transport and serializer name must be registered by the host
composition root. Generated projects register only the implementations selected
at project creation, so changing a name also requires adding the corresponding
package reference and startup registration.

### Listener Address and Transport

Use each transport at most once per process. Set a unique `Host` and
`Port` pair for each listener. `AdvertisedHost` defaults to `Host` when
blank. Set it when clients should connect to a different hostname.
WebSocket requires a `Path` such as `/ws`. Leave `Path` empty for TCP
and KCP.

KCP protocol tuning is configured through the transport package's
`KcpTransportOptions`, passed to `KcpTransport` on the client and
`KcpConnectionAcceptor` in the server's `RegisterEndpointTransport` factory.
The options are copied when the transport/listener is constructed. To load
these settings from configuration, bind your own options section and pass
it to the factory. `Lakona:Endpoints[]` does not bind KCP tuning options. See [KCP tuning](rpc/transport-contract.md#kcp) for defaults,
accepted ranges and the distinction between protocol windows and send budgets.

### Service Selection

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

### Connection Limits

`ConnectionLimits` bounds the RPC Sessions owned by this endpoint.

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
established connection, and `MaxPendingAcceptedConnections` bounds the RPC acceptor
queue separately.

### Serializer Profiles

`Serializer` names a wire profile. Use `RegisterEndpointSerializer(name, factory)`
in the application host on every node that may send notifications to sessions
using that profile, including business nodes with an empty `Endpoints` array.
The host creates one serializer per registration and shares it across concurrent
calls. Profile lookup ignores case and surrounding whitespace. For example, a
gateway and a worker can both register `inventory-json-v2` with a factory that
supplies the same `JsonSerializerOptions` and application converters. The
gateway selects `"Serializer": "inventory-json-v2"` on its client endpoint.

Deploy all nodes from the same application build. A profile name must identify
the same payload encoding, converter behavior and options across those nodes
and the corresponding clients. Give a wire-incompatible configuration a new
profile name. A node can resolve only its registered profiles.

### Serializer Ownership and Disposal

Returning a serializer from the factory transfers its disposal ownership to that
host. Do not return an instance whose disposal belongs to another container or
host. Multiple profile names may return the same instance within one host.
Cleanup deduplicates by object reference. The host records ownership
as each factory returns, so a later factory failure or null result does not orphan
earlier instances. Failed host construction disposes them with the container.

Dispose the host asynchronously when a serializer implements only
`IAsyncDisposable`. Async disposal prefers `DisposeAsync` and falls back to
`IDisposable.Dispose`. Synchronous disposal uses `Dispose` and rejects async-only
instances with an instruction to use async disposal. Cleanup attempts every owned
instance even if one throws, then reports the collected errors. Repeated cleanup
does not invoke an instance twice. `EndpointSerializerLifetimeTests` and the public
host tests in `BootstrapperLifecycleTests` cover these ownership boundaries.

## Application HTTP

The root ASP.NET Core application hosts business HTTP and management
routes on separate listeners. Each `Lakona:Http:Listeners[]` entry has
its own ID, bind address, request limits, and generated HTTP service
contracts. HTTP listeners leave `Lakona:Endpoints[]` unchanged.

Choose a unique `Id` per listener, a `Host` (IP address, `localhost`, or
wildcard), and a `Port` from 1 to 65535. List at least one service and
avoid duplicate names. Both limits must be positive. `MaximumBodyBytes`
defaults to `1048576` (1 MiB) and `RequestTimeoutSeconds` to `30`.
The [HTTP host](http.md#admission-and-failure-mapping) checks the body
limit even when the caller omits `Content-Length`.

For example, expose internal operations and public payment notifications
on different sockets.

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
          "Port": 21002,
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
The bind address and deployment network determine exposure. Lakona does not
attach a passive public/internal classification to a listener.
The complete contract is documented in
[Application HTTP](./http.md).

## Management HTTP

`Lakona:Management:Http` sets the shared management listener address
(default `127.0.0.1:20080`). `Lakona:Health` and `Lakona:Management:Admin`
enable routes independently. Both default to disabled with
`RequireLoopback` set to `true`. This example enables both on loopback.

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

Check readiness on the management port. See
[Guardrails](guardrails.md#readiness-scope) for response codes and diagnostics.

```bash
curl http://127.0.0.1:20080/_lakona/health/ready
```

`Lakona:Health:ClusterDiagnosticsEnabled` defaults to `false`. When explicitly
enabled it adds `GET /_lakona/health/cluster` to the existing health listener.
It remains subject to `RequireLoopback`. Its `cluster`, `view`, and member
`state` values are the local committed membership snapshot only. HTTP 200 does
not prove current quorum, distributed admission, or application readiness.

## Heartbeat

`Lakona:Heartbeat:Interval` (default `00:00:15`) and
`Lakona:Heartbeat:Timeout` (default `00:00:45`) define the Game client heartbeat
policy. Both must be positive, and Timeout must not be shorter than Interval.
Both settings and the positive session resume window must fit a UTC deadline.
Long durations are supported beyond a single platform timer interval. C#
clients split long native waits against one total budget and round fractional
milliseconds up when scheduling native timers. Replace unbounded sentinel
values such as `TimeSpan.MaxValue` with finite durations before upgrading.

The server sends the policy in each handshake, including reconnects. Game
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

### Replay History

Set `ReliablePush` on each endpoint that needs replay. It defaults to
`false` on every transport. Only `"ReliablePush": true` enables bounded
history across RPC connections. See
[Reliable Push and Resume](session.md#reliable-push-and-resume).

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

## Notifications

Use `Lakona:Notifications` to bound work waiting for delivery. Each
remote batch targets one gateway incarnation and one `GameSessionKey`.
Local sends skip the remote batch window.

| Setting | Default | Scope |
| --- | ---: | --- |
| `MaximumPendingPerSession` | `256` | Commands queued for one session |
| `MaximumPendingPerProcess` | `65536` | Commands queued across all sessions |
| `MaximumPendingBytesPerSession` | `134217728` (128 MiB) | Retained encoded bytes for one session |
| `MaximumPendingBytesPerProcess` | `536870912` (512 MiB) | Retained encoded bytes across sessions |
| `BatchWindowMilliseconds` | `0` | Flush immediately. A positive window combines concurrent dispatches for one session. Set `10` to retain the previous delay. |
| `MaximumBatchSize` | `256` | Commands per remote batch |
| `MaximumBatchBytes` | `262144` | Approximate serialized size threshold for combining small notifications |

A larger individual command flushes immediately in its own batch. The
final encoded RPC envelope, including routing, serializer and RPC overhead,
must fit within 64 MiB.

Byte limits must be positive. The producer's encoded-command queue and the remote
batch dispatcher each enforce these budgets for their own retained work, including
in-flight batches. They count payload/metadata buffers with a conservative routing
and record allowance. The totals approximate memory usage. Typed DTOs
waiting for serialization remain governed by the existing command-count limits.
Exhaustion returns `Backpressure` at that admission boundary. An already accepted
typed notification can fail later during encoding or remote admission. Caller
cancellation does not withdraw an admitted remote batch or release its bytes early.
Dispatcher shutdown cancels and joins in-flight work and fails unsent batches.
Batching never coalesces or overwrites accepted business notifications.

## Cluster

### Node-to-Node RPC

Set `Lakona:Cluster:Endpoint` to a TCP URI with a host that other
nodes can reach and a port distinct from every client RPC endpoint.
The default `tcp://127.0.0.1:21001` is suitable for local development.

`SendTimeoutMilliseconds` is a legacy positive integer projected onto `ClusterOptions` for custom consumers (default `3000`). Explicit settings produce warning `LAKONA10044`. Built-in calls do not use this value.

`Lakona.Game.Server` uses TCP and MemoryPack for node-to-node RPC. Nodes
complete [protocol negotiation](cluster.md#cluster-rpc-composition)
before decoding RPC payloads. Incompatible package generations fail
during connection setup.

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

### Membership Storage

`Lakona:Cluster:Membership` selects the provider and failure-detection
settings. The default `Memory` provider supports only one process.
Each Membership database, relational schema, or Redis key
belongs to exactly one environment. Use separate storage for development,
staging, blue/green deployments, regions, and distinct games. Lakona has
no logical cluster ID that isolates rows in shared storage.

The Membership Table holds only framework metadata. Keep application
storage under the game's own configuration roots. Applications can
deliberately share business data across environments independently of
Membership storage. See [Membership providers](cluster.md#providers)
for installation, permissions, and operating requirements.

#### PostgreSQL

A PostgreSQL deployment references
`Lakona.Game.Clustering.Postgres`, registers it in Server.App, and gives every
node the same membership connection string.

```csharp
using Lakona.Game.Clustering.Postgres;

server.AddServices(static (services, configuration) =>
    services.AddLakonaPostgresClustering(configuration));
```

Select the registered Adapter in configuration.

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
two Lakona Membership tables. It must not own the schema or have DDL rights.
Before starting or upgrading a cluster, stop all nodes and execute the single
`database/postgresql/membership.sql` shipped in
`Lakona.Game.Clustering.Postgres` with a separate deployment account. The SQL
installs or checks the current schema in one transaction. Nodes never create or migrate
tables. Missing installation fails startup. See
[PostgreSQL](cluster.md#postgresql) for the rollout order and
example grants.

#### Redis

Reference `Lakona.Game.Clustering.Redis` and call
`services.AddLakonaRedisClustering(configuration)` in the same
`server.AddServices` hook. When composing services directly, register
Redis after `AddLakonaGameServer`. The [Agar host](../samples/Game.Unity.Agar/Server/App/Program.cs)
shows the registration. Select the Redis provider and supply the key.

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
and must run on non-evicting, durable, highly available Redis infrastructure.
Membership metadata controls cluster admission and ownership.

#### MySQL

For MySQL 8, reference `Lakona.Game.Clustering.MySql`, call
`AddLakonaMySqlClustering(configuration)`, set `Provider` to `MySql`, and point
`ConnectionStringName` at the runtime MySQL connection. Before startup, a
deployment account must apply the package's single
`database/mysql/membership.sql` file. The game-server account receives data
permissions on the two Membership tables, never DDL or database ownership.

### Membership Settings

Use nonempty names for `Provider` and `ConnectionStringName`. All numeric
settings in this table must be positive. The four intervals below must
increase in this order or configuration binding fails.

```text
TableRefreshSeconds < IAmAliveSeconds < AllowedIAmAliveMissSeconds < DefunctEntryRetentionSeconds
```

| Setting | Default | Meaning |
| --- | ---: | --- |
| `Provider` | `Memory` | Registered Membership Adapter name. Built-in `Memory` is for one local process. |
| `ConnectionStringName` | `LakonaClusterPostgres` | Name under `ConnectionStrings` passed to the selected Adapter. |
| `Redis:Key` | `lakona:{membership}:table` | Redis Adapter hash key. It must contain a Redis Cluster hash tag. |
| `TableRefreshSeconds` | `5` | Interval for reading a newer committed table view. |
| `IAmAliveSeconds` | `30` | Table heartbeat interval and independent, monotonic table-contact safety window. Expiry permanently closes admission and cancels membership operations, even while a request is pending. Must exceed `TableRefreshSeconds`. |
| `AllowedIAmAliveMissSeconds` | `600` | Age after which a network-unreachable Active row can be cleared during startup. |
| `DefunctEntryRetentionSeconds` | `604800` | How long Dead incarnation rows are retained for diagnosis before cleanup. |
| `DefunctEntryCleanupIntervalSeconds` | `3600` | Interval between bounded cleanup passes. |
| `DefunctEntryCleanupBatchSize` | `1000` | Maximum Dead rows removed by one cleanup pass. |
| `ProbeIntervalSeconds` | `10` | Interval between network-probe rounds. |
| `ProbeTimeoutSeconds` | `2` | Direct-probe budget T. Indirect RPC allows 2T and forwards T to the helper. |
| `FailedProbesBeforeSuspect` | `3` | Failed rounds before committing a suspicion vote. |
| `MonitoredNodes` | `3` | Successors each Active node monitors on the hash ring. |
| `IndirectProbes` | `2` | Other nodes asked to verify a failed direct probe. |
| `VotesForDeath` | `2` | Desired distinct votes before a member becomes Dead, capped for small clusters. |
| `SuspectVoteLifetimeSeconds` | `180` | Age after which a suspicion vote no longer counts. |

See [Cluster Membership](cluster.md#cluster-membership) for joining,
failure detection, fencing, and routing.

## Timers

`Lakona:Timers:MaxActiveTimers` is the process-wide budget for framework-owned
Hotfix timers and defaults to `65536`. Creating another timer when the budget is
full fails immediately. The framework does not queue, retry, or evict an
existing business timer. Destroyed heap entries are compacted amortized after
they materially outnumber live registrations, without a background cleanup
loop.

The budget covers Actor timers across all activations. Cancellation stops
future delivery immediately, but an in-flight callback retains its capacity slot
until it actually returns. Queue saturation delays admitted timers without
discarding them. See [timer semantics](actor.md#timers).

The `Lakona.Game.Timer` meter reports `lakona.game.timer.active`,
`lakona.game.timer.heap.entries`, `lakona.game.timer.heap.stale`, and
`lakona.game.timer.capacity.rejected` without Timer ids or other high-cardinality
tags.

## Hotfix Development Reload

`Lakona:Hotfix:DebugWatcher` controls the local-development watcher that
rebuilds and reloads the current Hotfix output through `reload.signal`. Its
runtime default is `Off`. Generated local projects explicitly set it to `On`.
Full server packages use `Off` in their staged configuration and reject an
override that enables the watcher. Use the installation and activation flow in
[Packaging and Deployment](./deployment.md#hotfix-installation-and-activation).

## Logging

`Lakona:Logging:Rpc:IncludePayload` and
`Lakona:Logging:ClusterRpc:IncludePayload` independently enable payload
logging for client and cluster RPC. Both default to `false`. See
[Logging](logging.md) for provider selection, log levels, and payload
handling. Use the OpenTelemetry SDK and standard `OTEL_*` settings for
[Observability](observability.md#opentelemetry-setup).

## Validation

Missing boolean, integer, and seconds settings use their defaults.
Explicit malformed values, including empty strings and non-finite
seconds, fail startup with the full configuration path. Check
[array precedence](#environment-variables) if an override appears to
have no effect.

The runtime rejects legacy sections that declare Actor hosts, Startup
Actors, or telemetry exporters. Use [roles and typed Actor declarations](#node-roles-and-actor-hosting)
and the OpenTelemetry SDK.

Framework configuration checks run before listeners open. A successful
bind alone does not establish readiness. Lakona emits
`Lakona server started successfully. NodeId={NodeId}. LakonaBuildTag={LakonaBuildTag}.`
after Startup replicas and lifecycle callbacks complete, cluster
registration succeeds, and enabled listeners bind. Use the
[management listener](#management-http) to check
[readiness](guardrails.md#readiness-scope) throughout the process lifetime.
