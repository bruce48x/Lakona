# Cluster

Lakona uses one shared Membership Table as the source of truth for a cluster.
Every server process reads and updates that table; server processes do not
elect a leader and do not copy a membership log between themselves.

For local development, the default in-memory table gives one process the same
lifecycle as a distributed node. A multi-process deployment selects an
external Membership Adapter package. The game servers may still be stateless
with respect to business data: the table stores only framework membership
metadata.

The cluster has three cooperating parts:

1. Membership says which exact process incarnations are `Active`.
2. Actor Directory records the exact node and activation which currently own an
   Actor.
3. Routing checks both facts before a remote request enters an Actor mailbox.

```mermaid
flowchart LR
    T["Membership Table<br/>Joining / Active / Stopping / Dead"]
    M["Local membership snapshot"]
    P["Actor placement"]
    A["Actor Directory<br/>exact owner + activation"]
    R["Cluster route validation"]

    T -->|"ordered reads"| M
    M -->|"Active candidates"| P
    P --> A
    M -->|"NodeReference + view"| R
    A -->|"activation id"| R
    R --> B["Remote Actor mailbox"]
```

## Terms

| Term | Meaning |
| --- | --- |
| `NodeId` | Stable operator-facing process slot, such as `data-1`. |
| `BuildTag` | Exact application compatibility identity shared by every node in one cluster, such as `Release1`. |
| `ClusterIncarnationId` | Random fencing identity created when an environment first creates its Membership metadata. |
| `NodeIncarnationId` | Random identity for one process lifetime. It changes on every restart. |
| Membership generation | Monotonic number allocated once for a process incarnation and reused across join retries. It orders competing incarnations without comparing machine clocks. |
| `NodeReference` | Exact cluster, node id, and process-incarnation identity. |
| `MembershipViewId` | Monotonically increasing version of the committed table. |
| `IAmAliveTime` | Low-frequency evidence that one process can still reach the table. It is not the failure detector. |
| Suspicion vote | A committed report that one observer repeatedly failed to probe one target. |

`NodeId` is a readable name, not a fencing token. Two process lifetimes may
both be called `battle-1`, but their `NodeReference` values differ.

## Distributed Identity And Request Lifetime

Cluster safety uses several identities with different lifetimes:

```mermaid
flowchart TB
    C["ClusterIncarnationId<br/>one membership-table lifetime"]
    N["NodeReference<br/>cluster + NodeId + NodeIncarnationId"]
    A["Actor activation<br/>ActorId + owner + activation id"]
    Q["One invocation<br/>invocation id + membership view + TTL"]
    C --> N --> A --> Q
```

| Value | Changes when | Purpose |
| --- | --- | --- |
| `NodeId` | Configuration changes | Names one deployment slot. |
| `ClusterIncarnationId` | Membership metadata is created again | Rejects traffic belonging to another table lifetime. |
| `NodeIncarnationId` | The process restarts | Rejects traffic for the previous process in the same slot. |
| `MembershipViewId` | A membership row or descriptor commits | Proves which committed membership view selected a route. |
| `ActorActivationId` | An Actor is recreated | Rejects traffic for an older in-memory Actor instance. |
| Time to live (TTL) | Every call | Bounds the call without comparing clocks from different machines. |

Only a confirmed local join establishes this process's `NodeReference`.
The first Directory view, Startup Actor affinity operations, and local
Startup Actor dispatch all check that identity. A missing or conflicting
incarnation cannot claim the local slot by name. Standalone Actor hosting
requires no cluster join.

A routed request carries the exact target `NodeReference`, Actor activation
id, membership view, and remaining TTL. The sender converts its
local deadline into a duration before serialization. The receiver starts a new
monotonic countdown from that duration, so clock skew between two machines
cannot expire a healthy request early. A receiver may be on a newer table view, but
it must still see its exact incarnation as `Active` and the activation id must
still match the `Valid` entry in its `ActorActivationCatalog`. Validation and
dispatch use the same Catalog entry, so a delayed request for activation A7
cannot pass validation and then execute on replacement A8. A receiver behind
the sender's view waits within the invocation's remaining TTL for its committed
Membership snapshot to catch up, then repeats the exact node and activation
validation. If the view does not arrive before the deadline, the request is
cancelled without entering the Actor mailbox. The receiver checks its monotonic
budget after decoding and again at mailbox publication, including after a wait
for capacity. A tell that expires before acceptance returns `Expired` with
`DefinitelyNotExecuted`. Expiry does not authorize an automatic routing retry.

Caller cancellation stops the local wait without sending a remote cancellation
message. After mailbox admission, queued and running Actor work continues even
if the receiver's TTL expires. Behavior methods do not receive a caller
`CancellationToken`. Cancellation, timeout, disconnect,
and any other failure after sending are therefore indeterminate and are never
retried automatically. A stale exact route may be resolved and retried once
only when the receiver or local Membership check proves that the Actor method
did not enter its mailbox. The receiver checks admission of this request.
A downstream lookup failure cannot authorize replay of an accepted request,
even when the downstream method targets the same Actor.

Connections are shared for the same exact route or endpoint contact. A caller
that stops waiting leaves the connection attempt running for other users. A
successful attempt remains reusable even if all waiters left. A failed attempt
evicts only its own cache entry after cleanup, so the next lookup can reconnect.
This does not replay any failed application request.

Long TTLs use successive one-shot timers against the same monotonic deadline.
Each tick checks remaining time. A failure to schedule the deadline before
dispatch returns `ExecutionFailed` and `DefinitelyNotExecuted`, never `Expired`.
A later scheduling failure stops the wait without authorizing a retry.

The deadline timer signals cancellation. The invocation owner waits for
timeout callbacks before releasing the cancellation source. Callback and
logging failures during cleanup cannot replace the invocation outcome or
make it eligible for retry.

A remote Actor method that throws an unexpected exception replies with
`ExecutionFailed`. The caller receives an `ActorCallException` with status
`Failed`. An unreachable target node produces `NodeUnavailableException`.
A rejected stale target proof returns `RouteNotFound` before mailbox admission.

An accepted resultless tell also transfers ownership to the remote Actor
mailbox, so the work outlives the caller's RPC wait. Business cancellation is
an explicit domain operation rather than a transport signal.

## Formation, Admission, And Identity Conflicts

There is no peer discovery phase and no permanent coordinator. Before a process
can write a `Joining` row, it must match the exact BuildTag stored in Membership
metadata. The first joining process establishes that value. A mismatch fails
before the node becomes visible to the cluster; there are no compatibility
ranges or per-Actor exceptions.

A compatible process joins by writing a `Joining` row to the Membership Table
with a compare-and-swap (CAS):

```mermaid
sequenceDiagram
    participant N as New process
    participant T as Membership Table
    participant P as Active peers

    N->>T: allocate generation with BuildTag
    T-->>N: accept exact match or reject mismatch
    N->>T: insert Joining(NodeReference, endpoint)
    T-->>N: committed table version
    N->>P: direct probe each current Active peer
    N->>P: ask peer to probe this Joining process
    N->>N: recover framework-owned state
    N->>T: CAS Joining -> Active + descriptors
    T-->>N: new committed table version
    N->>N: open distributed-work admission
```

The two-way connectivity check catches advertised endpoints which other nodes
cannot reach. It applies to Active rows whose table heartbeat is recent. A node
does not become `Active` merely because it can write to PostgreSQL.

Only one non-`Dead` row may use a stable `NodeId`. Before joining, a process
allocates a monotonically increasing generation from the shared table. A
higher generation atomically marks the older incarnation `Dead` and inserts
the replacement. This does not depend on host clock order. The older process
is fenced as soon as it reads the table or handles a request against a newer
membership view. This rule also handles a full deployment restart without
requiring operators to clear membership rows.

Running two live processes intentionally configured with the same `NodeId` is
an operator error. The newer process wins; the displaced process stops instead
of allowing two owners for one logical slot.

Newer means a higher storage-allocated generation, not a later wall-clock
startup time. Generation allocation is attempted once per process incarnation,
outside the startup retry loop. A failed or canceled allocation ends that startup,
including when storage committed but the response was lost. A fresh process
incarnation may start again; unused generation numbers are harmless gaps.

After allocation succeeds, read failures and join CAS conflicts retry with the
same cluster incarnation and generation. Lost insert/replace responses are
reconciled by reading the exact local row. Join completes only after confirming
that row is still `Joining` with the allocated generation in the same cluster.
A changed cluster, a local row that is Dead or otherwise invalid, a missing
confirmed write, or a newer same-named incarnation fences the join. Fencing is
terminal for that manager.

A delayed process may never have seen the replacement. Each successful insert
or replacement therefore also stores the highest committed generation for its
stable `NodeId` in the same atomic operation as the member and view change.
After all rows for that slot have been cleaned up, a join with an equal or
lower generation is still fenced. A failed CAS or an unused allocation cannot
raise that limit. Other node names are independent. Keep node names stable:
the store retains one generation per distinct name for the lifetime of the
cluster incarnation, regardless of the diagnostic retention period.

## Membership Table

### Providers

`Memory` is the default provider. Its scope is one process, so it is suitable
only for local single-node development and unit tests.

`Postgres` is supplied by the optional `Lakona.Game.Clustering.Postgres`
package. The application registers that Adapter in Server.App, while
`Lakona.Game.Server` retains the Membership state machine and has no Npgsql
dependency. Its deployment schema defines:

- one singleton row in `lakona_membership_cluster` for the cluster incarnation,
  exact BuildTag, and global version;
- `lakona_membership_member` for member rows, descriptors, liveness time, and
  suspicion votes;
- `lakona_membership_generation` for each stable node's highest committed
  generation within the cluster incarnation;
- a partial unique index preventing two live rows for one stable `NodeId`.

The game-server process never creates or alters these objects. Before the first
node starts, apply the package's single
`database/postgresql/membership.sql` file with a deployment account. Stop all
nodes using the schema before running it. The script installs into an empty
Membership namespace, upgrades schema 1 or checks schema 2 in place. It runs in
one transaction under a PostgreSQL advisory lock.

For example, after extracting the SQL from the
`Lakona.Game.Clustering.Postgres` package:

```bash
psql "$LAKONA_DEPLOYMENT_CONNECTION" \
  --set ON_ERROR_STOP=1 \
  --file database/postgresql/membership.sql
```

`LAKONA_DEPLOYMENT_CONNECTION` belongs to deployment automation, not to the
game-server container or process.

Both relational installers preserve existing Membership data on reapplication.
They check the installation marker, required columns and unique live-member
index. A partial installation or incompatible marker requires operator action.
Verify the target environment and inspect the tables before deciding whether
to provision fresh Membership storage. Resetting it creates a new cluster
identity, so all nodes using the previous storage must be stopped first.

The runtime connection must belong to a different, low-privilege role. A
typical PostgreSQL grant, adjusted for the deployment's schema and role names,
is:

```sql
GRANT USAGE ON SCHEMA game_cluster TO lakona_runtime;
GRANT SELECT, INSERT, UPDATE
    ON game_cluster.lakona_membership_cluster,
       game_cluster.lakona_membership_generation
    TO lakona_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE
    ON game_cluster.lakona_membership_member
    TO lakona_runtime;
```

Do not make `lakona_runtime` the schema or table owner and do not grant it
`CREATE`, `ALTER`, or `DROP`. At startup the provider performs one read-only
shape check. A missing table, missing column or incompatible marker identifies
a schema problem. Check the target database and schema before scheduling an
offline deployment. A denied read identifies a runtime grants problem and
preserves the provider's original cause. Connection failures, authentication
errors during connection, lock timeouts and cancellations retain the native
error. These rules also apply to MySQL. Initial generation allocation still
ends this startup on any failure, even if the underlying cause is temporary.

`MySql` is supplied by the optional `Lakona.Game.Clustering.MySql` package and
uses InnoDB transactions for the same table-wide and row-wide CAS contract.
MySQL has no partial unique index, so the schema exposes a generated
`live_node_id` only for non-Dead rows and places a unique index on that value.
This preserves the rule that one stable NodeId has at most one live process
incarnation.

For portable node names use 1–128 Unicode scalar values, with no NUL, no
trailing ASCII space and at least one non-whitespace character. Case matters.
A supplementary character counts once. MySQL rejects incompatible names before
a write because its `utf8mb4_bin` index ignores trailing spaces. Other providers
can still store longer names. Before moving to MySQL, retire incompatible slots
and migrate their references explicitly. Never truncate or trim a live slot
to force it to fit.

As with PostgreSQL, game servers do not create or alter MySQL tables. Stop the
cluster and apply the package's single, repeatable
`database/mysql/membership.sql` file with a deployment account that can create
temporary tables and alter the cluster table comment. Use a dedicated connection
and close it on error to release the deployment lock. MySQL commits DDL
individually. The runtime account needs `SELECT`, `INSERT` and `UPDATE` on all
three Membership tables and `DELETE` on `lakona_membership_member` only.
Keep DDL and database ownership with the deployment account. The Adapter
verifies the schema marker, required columns, stored `live_node_id` expression,
binary collation and full-column unique index before joining. The installer
checks the same constraint before upgrading an existing schema. Use the
packaged definition. A different expression, even one expected to be
equivalent, requires offline review. Neither check modifies an existing
column or index to make it pass.

Local development may apply the same SQL with a development database owner
before starting game nodes. Business database schemas remain application-owned
and use the application's chosen migration process; Lakona's Membership SQL
never creates business tables.

`Redis` is supplied by the optional `Lakona.Game.Clustering.Redis` package. It
stores the complete Membership Table in one Redis hash and executes every CAS
transition atomically with Lua. A new key starts at schema 2 automatically.
The configured key must contain a Redis Cluster hash tag, such as the
default `lakona:{membership}:table`, so every field remains in one slot.

The Redis Membership Table owns its lazily created connection from the start
of the connection attempt. Canceling an operation ends only that caller's wait;
other operations reuse the same pending attempt. Disposal rejects new work,
waits for an in-flight connection attempt and closes any connection it returns.
The connection attempt's configured timeout can therefore affect disposal
latency. Failed connection attempts may be retried while the table remains active.

After submission the driver owns command execution. Canceling a wait cannot
recall a command or prove whether Redis committed it. The table observes late
results and logs the failure type if a detached command fails. It does not
resubmit the command. In particular, reconcile an uncertain generation
allocation before initiating a new operation. Disposal closes admission and
joins submitted reads and scripts before disposing the connection. Configure
finite driver command and connection timeouts to bound shutdown latency.

Membership is control-plane data, not a disposable cache. A production Redis
deployment must use persistence and high availability appropriate to the
environment, must not evict the Membership key, and must restrict access to
that key. Lakona deliberately does not set a TTL: deleting or evicting it while
nodes are running creates a different cluster incarnation and fences the old
nodes. Use a separate Redis deployment or an operationally isolated keyspace
when application cache policy can evict data.

#### Moving from Membership schema 1 to schema 2

1. Stop **all** processes using this storage, including paused startup attempts.
   Back up the complete schema or key. Older data can only reveal generations
   for rows still present. A name whose history was already purged cannot be
   reconstructed. Do not resume pre-upgrade processes or mix Adapter versions.
2. For PostgreSQL or MySQL run the packaged `membership.sql` in the intended
   schema or database and grant runtime access to the new generation table.
   For Redis run the packaged script once against the exact existing key,
   for example `redis-cli --eval database/redis/upgrade-membership-v1.lua 'lakona:{membership}:table'`.
   A Redis result of 1 means upgraded and 0 means already current.
3. These scripts preserve identity, BuildTag, allocation counter, view and
   member rows. They record the highest retained generation per name. Reapplying
   them after cleanup preserves the stored limits. On error keep nodes stopped
   and inspect the original data and any partially committed MySQL DDL.
4. Start fresh processes with the new server and matching Adapters. Older
   Adapters cannot use schema 2. To roll back before restarting, restore the
   complete pre-upgrade backup while all writers remain stopped. Once new
   writes have started, fix forward to retain the new ownership decisions.

The Membership Table has no logical cluster or service namespace. One database,
relational schema, or Redis Membership key belongs to one Lakona environment
and therefore one cluster. Separate games, deployment environments, regions,
or blue/green stacks use separate storage. `ClusterIncarnationId` remains an
automatic runtime fence; it is not a user-selected namespace.
Numeric RPC `ServiceId` values still identify method groups on the wire; they
are protocol constants and are unrelated to deployment or environment
isolation.

BuildTag and Hotfix version serve different purposes. BuildTag says whether two
server processes may belong to the same cluster at all. Hotfix version names one
reloadable package generation. Adjacent Hotfix versions may coexist during a
rolling update only when their BuildTag is identical.

Each structural change advances the global version and the affected row version
in one transaction. Callers supply the versions they read; stale writers lose
the CAS and retry from a fresh snapshot. Heartbeat writes update only
`IAmAliveTime`, so routine liveness does not create a constant stream of new
membership views. A structural change must reserve the next view version before
publishing a row. Exhaustion rejects the change without modifying that row.

Heartbeats advance only at the provider's stored UTC precision. PostgreSQL stores
microseconds (10 .NET ticks). In-memory, MySQL and Redis store individual ticks.
An unchanged or older timestamp therefore returns false, including an advance
lost during precision conversion. False can also indicate a missing or dead
incarnation. Read the current row before making ownership decisions. Across
providers use microsecond-aligned times and compare against the returned
heartbeat for structural updates.

Membership v1 admits at most 1,024 `Joining` and `Active` members. The shared
join manager checks the projected count before inserting or replacing a row,
then commits against that same table version. A concurrent structural change
forces a reread and another capacity check. Replacing a `Joining` or `Active`
incarnation uses its existing slot; replacing `Stopping` or restarting `Dead`
requires a free slot. Neither historical `Dead` rows nor `Stopping` rows count
toward this routing limit. Confirmation of an already committed exact Joining
row is not a new admission, including after a lost write response.

Capacity exhaustion raises `ClusterMembershipFencedException` before the member
write and ends startup without retrying. Once a slot is free, restart the rejected
process. Its allocated generation is not reused or rolled back. The existing
snapshot size check remains a defensive invariant. Upgrade all joining processes
to receive this admission check; direct writes through `IMembershipTable` must
preserve the same invariant.

During connectivity validation and recovery the starting host renews its
`Joining` row every `IAmAliveSeconds`. The node cannot accept distributed work
during this time. A proven loss of identity cancels recovery. Activation and
startup rollback both wait for the renewal operation to exit, even if the
provider takes time to honor cancellation. A failed startup that never opened
for work can withdraw straight to `Dead` after draining, without reporting a
graceful `Stopping` transition.

A long startup may continue as long as it renews. The host's startup
cancellation policy controls the overall deadline. The periodic refresh on
the first Active node in ordinal order may reclaim **one** Joining slot whose
last heartbeat is older than `AllowedIAmAliveMissSeconds` (strictly greater).
The oldest heartbeat is considered first. Only the committed transition to
`Dead` revokes the slot. A heartbeat, activation or replacement that wins the
race invalidates that proposal. Changing the observer's role or incarnation
also invalidates it. Later startup work cannot revive a revoked incarnation.
Active nodes remain subject to the separate probe and suspicion rules.

At capacity, check the Joining count and oldest startup age in the rejection
message or [cluster metrics](./observability.md). An old but renewing startup
can still be healthy. Inspect its recovery participant before intervening.
To withdraw a stuck startup, stop that exact process and let the maintenance
owner reclaim its slot, or restart its stable `NodeId` with a fresh process.
If every slot is Joining and there is no Active owner, confirm one old process
is stopped and reuse its name to bring up the first Active node. An unadmitted
new name cannot revoke another process. Never delete Membership rows manually.

Deploy renewal support on all nodes before enabling reclamation. For upgrades
from a version without Joining heartbeats, use a coordinated restart. Keep
heartbeat and expiry settings consistent across hosts.

The process start timestamp and its first contact with the table are separate.
Each join attempt samples `IAmAliveTime` when proposing its new row. After
connectivity checks and recovery, each activation attempt confirms a current
heartbeat for the exact local incarnation before publishing Active. This also
covers retries after an activation response was lost. A rejected heartbeat
requires a reread showing an equal or later value on that same incarnation.
A concurrent replacement invalidates the structural CAS. Every heartbeat
write checks the cluster incarnation, stable name and process incarnation
in the same operation. A copied member row in another cluster cannot accept
heartbeats from the previous cluster. Clocks must be
synchronized within the configured liveness margin.

Structural updates, including descriptor refreshes, preserve the stored
`IAmAliveTime`. Only the heartbeat operation advances it after insertion.
`TryUpdateAsync` additionally compares
the proposal's `IAmAliveTime` with the stored value when transitioning to `Dead`,
in the same atomic commit as the row and view version checks. A heartbeat that
wins this race rejects the stale death proposal without changing either version.
The caller rereads and reevaluates its decision: startup must recheck heartbeat
expiry, while suspicion still uses the probe votes rather than heartbeat freshness.
Generation-based replacement remains a separate operation and preserves the old
incarnation's heartbeat while fencing it.

Custom `IMembershipTable` providers must implement these update semantics
and the durable generation check. Return `false` on ordinary CAS conflicts.
Throw `ClusterMembershipFencedException` if an otherwise eligible insert
would reuse or regress a committed generation. The method signatures are
unchanged. Upgrade the server and all writers together.

`Dead` rows are retained for a bounded diagnostic period and then removed in
small batches. Cleanup does not advance the Membership view because those rows
have already left every routing snapshot.

### Member states

```mermaid
stateDiagram-v2
    [*] --> Joining
    Joining --> Active: connectivity and recovery complete
    Joining --> Dead: startup abandoned, expired or replaced
    Active --> Stopping: graceful shutdown begins
    Active --> Dead: enough suspicion votes
    Stopping --> Dead: shutdown completes
    Dead --> [*]
```

`Dead` is final. A restarted process creates a new incarnation; it never
revives an old row.

Only `Joining` and `Active` rows are projected into normal routing
snapshots. `Stopping` immediately removes a node from new placement and
routing, while retaining an auditable transition in the table.

### Failure detection

The table is authoritative, but PostgreSQL does not decide whether a game
server is reachable. Active nodes probe a small, deterministic set of
successors on a hash ring:

```mermaid
flowchart LR
    A["node A"] --> B["node B"]
    B --> C["node C"]
    C --> D["node D"]
    D --> A
    A -. "also monitors next successors" .-> C
```

The default is three monitored successors per node. Cluster-wide probe traffic
therefore grows roughly in proportion to the node count instead of every node
probing every other node.

One missed direct probe is not a death decision:

1. The observer tries a direct probe.
2. On failure it asks up to two other Active nodes to probe the target, rotating
   the selection each round.
3. After three confirmed failed rounds since the last success, it commits a suspicion vote.
4. The target becomes `Dead` only after enough distinct, non-expired votes.
5. The committing node gossips the new table version; receivers fetch rows from
   the table instead of trusting gossip payloads.

Probes carry `Succeeded`, `Failed`, or `Unknown` (the default) through RPC.
Once the exact local member leaves the serving view or loses membership,
late probes return `Unknown` and gossip cannot start another refresh. If a
peer-triggered refresh discovers replacement, the manager still fences the
old node. Its previous view cannot justify a successful probe. Other refresh
failures retain their normal error and cancellation paths.
Direct connection refusal, connection loss, and timeout are `Failed`. Failure
to reach an intermediary is `Unknown`; a valid reply carries its actual target
probe result. Rejected requests, unverified identities, missing replies, and
remote handler errors are also `Unknown`. Caller cancellation propagates.

Direct success or any successful intermediary clears the failure count. After
a direct failure, at least one intermediary must report `Failed` and none
report success for the round to count once. All-`Unknown` intermediary results
preserve the count but neither add nor refresh a suspicion vote. When no
intermediary exists, as in a two-node cluster, direct failures count. Existing
but unreachable intermediaries do not trigger that fallback. Helpers never
contribute additional stored votes on behalf of the observer. Persistent
uncertainty can delay death detection indefinitely.

`ProbeTimeoutSeconds` is the direct-probe budget T. An indirect RPC has a 2T
budget and carries T to the intermediary for its target probe, leaving time
for forwarding and the reply. Budgets use relative durations, not synchronized
clocks or the intermediary's local timeout configuration.

The effective vote threshold cannot exceed what the current cluster can
provide. This preserves progress in a small cluster while requiring
corroboration when several nodes are available.

A suspicion vote counts only when its timestamp is not later than the deciding
node's current time and remains inside the configured vote lifetime. A vote
from a machine whose clock is ahead is retained for diagnosis but cannot cause
an early death decision.

`IAmAliveTime` has a different job: it helps operators and startup distinguish
old rows. A slow table heartbeat does not itself evict a process. During
startup, both directions must succeed before admission. Only an expired table
heartbeat together with a failed direct probe to the old peer permits clearing
its defunct Active row. An unknown result or a failed reverse probe alone blocks
joining without evicting that peer. This lets a
cluster recover after a complete crash without treating database congestion
alone as network death.

### Table outages

When a table read temporarily fails, a node keeps its last committed snapshot
for at most the configured `IAmAliveSeconds` safety window and retries. It does
not invent a smaller cluster, elect a local leader, or rewrite membership from
memory. If table contact is not restored inside that window, the node closes
distributed-work admission and stops itself. This bounds how long a replaced
but table-isolated process can continue serving.

A short table outage therefore favors continuity for already-known routes but
pauses membership changes. Once a node observes that its own exact row is
`Dead` or absent—or exceeds the table-contact safety window—it closes
distributed-work admission and stops. This fence is permanent. A descriptor
write is confirmed only when the read back from storage still has the same
cluster, node incarnation and generation, with the expected status and at
least the committed row version. Unrelated changes and newer descriptors from
that same incarnation can advance the view. Shutdown confirms `Stopping` and
then `Dead` separately.

Refreshes from gossip, probes, directory catch-up and table maintenance all
apply the same identity check. A confirmed loss closes admission and withdraws
readiness before the caller sees the failure. The membership worker requests
host shutdown so application callbacks can wait for the discovering request
to finish. An observer rechecks its own identity in the same table view used
to vote or declare a stale peer dead, including after a write conflict.

One Membership service owns two independently progressing, serial asynchronous
loops: table refresh/heartbeat/defunct cleanup, and peer gossip/probing/suspicion.
If shutdown cancels the queued background task before either loop starts, there
are no workers to join; graceful shutdown can still publish `Dead`. Cancellation
of the caller's stop deadline and failures from started workers remain observable.
Initial gossip runs in the peer loop after activation; it does not delay the
start of table maintenance or replace the startup two-way connectivity check.
Peer rounds never overlap or queue missed ticks. Each completed round is followed
by `ProbeIntervalSeconds` before the next round starts. Slow probes or gossip can
delay failure detection, but cannot prevent this node from contacting the table.
An individual gossip RPC timeout is a best-effort delivery failure, including
when the transport reports its own deadline through cancellation; only lifecycle
cancellation stops the peer loop.
Failure evidence remains owned by the peer loop; concurrent table snapshots are
published monotonically and suspicion commits retain their conditional checks.

The safety deadline runs independently of both loops, starting when
activation in the table succeeds (before startup gossip). Successful table
refresh, heartbeat, or cleanup renews it only while the previous window is
still valid. Peer probes and gossip do not renew table contact. A pending
request cannot postpone expiry, and a late successful result cannot reopen
admission or renew an expired window.

Both loops share the host and safety cancellation budget. Unexpected termination
of either loop fences admission, requests shutdown, and cancels its sibling;
the service observes both tasks through completion. Entering `Stopping` cancels
peer communication without stopping table maintenance during Actor cleanup.
Final Membership shutdown cancels and joins both loops before publishing `Dead`.
If its shutdown budget expires before they finish, shutdown reports cancellation
and does not publish `Dead` as if cleanup had completed. Peer results arriving
after cancellation cannot start another probe, gossip, or suspicion operation.

Local elapsed time is monotonic; UTC remains the format for persisted table
timestamps. A deadline timer closes admission before requesting shutdown and
canceling membership operations. Those operations share the remaining,
renewable table-contact budget, including startup gossip and descriptor
refresh. Admission also checks the deadline, so a delayed timer callback does
not allow new work after expiry. A provider that ignores cancellation can
delay its own completion, but cannot keep admission open. Previously admitted
work follows the normal shutdown drain contract; expiry does not forcibly
abort Actor methods. Shutdown disposes the deadline timer. This is an
in-process admission guarantee, not a hard real-time process termination
guarantee during scheduler starvation or process suspension.

## Cluster RPC Composition

Node-to-node RPC is framework-owned TCP plus MemoryPack. It is separate from
client-facing endpoints and serializers.

The protocol identifier is `lakona.cluster.v9`. Peers negotiate this
identifier before decoding cluster payloads. Version 9 requires the retiring
host's cluster, node and process incarnation on directory release (method 5).
Version 8 accepts releases by activation ID alone, so peers reject it at
handshake even though the request fields have the same layout.

Notification publishers can query
the session owner for its committed serializer profile. Relayed notification
commands carry that profile and the final endpoint-encoded business payload.
Earlier protocol generations are rejected; mixed-version operation is
not supported. Stop the old cluster before deploying all nodes with the new
runtime. Use a new BuildTag and a new Membership store for this compatibility
boundary, since a store retains its established BuildTag. An old Membership
store may instead be cleared only after all old nodes have stopped. Do not
roll old and new nodes through the same running cluster.

Membership RPC contains only probes and version gossip. The selected Membership
Adapter remains the authority for state transitions. Gossip is an optimization
which asks another node to refresh; it cannot directly install a membership
row.

Types below `Lakona.Game.Cluster.Rpc` are internal implementation details.
Applications compose the high-level game server and use the public membership
identity and snapshot contracts rather than replacing the wire protocol.

Typed Hotfix Actor calls retain requests until a cached MemoryPack codec writes
into the final RPC envelope. Received payloads use owned frame slices and replies
use direct writers, without Type-based serializer reflection, intermediate array
copies or `ClusterMessage` payload wrapping. Allocation changes to this path need
a focused benchmark and architecture assessment; shared buffer ownership follows
[RPC frame ownership](rpc/architecture.md#frame-ownership).

The outbound channel owns a connection during negotiation. The factory owns
the negotiated transport until the RPC client constructor returns. From then
on only the runtime disposes the transport, even if startup fails. Connection
failure retains its original exception. A concurrent cleanup error is attached
as `Lakona.ClusterConnectionCleanupFailure` when the exception allows it.

The outbound client factory observes RPC connection state changes and evicts
`Stopped` or `Disposed` runtimes from its connection cache. Because state
notifications are asynchronous, it also checks the runtime state before
returning a cached client. Subsequent callers share one new connection attempt
on demand; already-issued requests are not replayed. A stopped runtime keeps
draining responses already received, and transport cleanup follows
`Disconnected`. The factory retains ownership of evicted clients until cleanup
finishes so shutdown also cancels and joins clients still draining.
Shutdown closes admission before invoking any callbacks. All synchronous
and asynchronous disposers share one completion and its final outcome.
Cancellation and disposal begin for all owned clients before shutdown waits.
Failures from cancellation, connected clients and final disposal are reported
after cleanup, in that order. A failed connection attempt reports its own
startup and cleanup errors to its waiters.

Warm cache hits reuse their existing entry without constructing a candidate,
connection delegate, or lazy connection task. Entry creation happens only on a
miss under the factory lifecycle lock. Concurrent callers for the same key share
one connection attempt; canceling a caller only cancels its wait, while factory
shutdown cancels and joins the owned attempt. Both exact-route and formation
contact lookups retain the same state checks and ownership rules.

Connections are cached by exact node incarnation and endpoint. Directory
handoff may still contact an old incarnation while a newer one is already in
use, so acquiring either connection does not evict or dispose the other. Each
connection ends on its own disconnect/disposal or factory shutdown; NodeId
alone does not determine its lifetime.

A late request using an old incarnation can reconnect to a reused endpoint and
leave an additional live connection under the old cache key. That connection
is retained until its actual disconnect or factory shutdown; this is not an
idle-connection eviction policy. Fixed-endpoint TCP restart coverage verifies
that current-incarnation, endpoint-contact, and late previous-incarnation
connections are reused within each generation, reclaimed after each peer
restart, and all closed at final factory shutdown.

These local connection observations do not update Membership or Actor
Directory ownership. Failure detection and exact-incarnation routing remain
authoritative; a connected runtime does not guarantee a subsequent RPC succeeds.

## Consensus Model And Scope

Membership no longer runs consensus among game-server processes. The selected
Membership Adapter serializes table creation and CAS updates in its external
store.

Actor Directory remains a separate cluster subsystem. It chooses one exact Actor
activation owner and uses its own transfer/recovery rules. Membership says
which process incarnations may participate; it does not store game Actor state
and does not turn PostgreSQL into an Actor database.

This boundary is intentional:

- Membership answers “which processes are currently allowed to receive work?”
- Actor Directory answers “which exact activation owns this Actor?”
- Application storage answers “which business data survives?”

## Heartbeat Failure, Fencing, Gate, And Barrier

The distributed-work admission gate is closed while a node is `Joining`,
while graceful shutdown drains work, and after terminal fencing. Client and
application HTTP readiness report this state instead of accepting work which
cannot be routed safely.

Before activation, recovery participants rebuild framework-owned state against
the committed snapshot. Only after every participant succeeds may the node
publish its descriptors as `Active` and open admission. Startup failure keeps
the node out of placement.

The exact `NodeReference` is checked at ingress and again where ownership
matters. Consequently, delayed requests for a replaced process cannot become
valid merely because the replacement reused its endpoint or stable name.

## Sticky Actor Placement

Placement considers only `Active` members whose published actor-host
descriptors match the requested Actor and placement policy. The selected
candidate does not become authoritative until Actor Directory commits an exact
owner and activation id. Placement itself does not reserve that record. It
sends an exact `ActorId + NodeReference + ActorActivationId` proposal, and the
selected node first records it as a non-callable `Creating` Catalog entry, then
acquires the claim before opening mailbox admission. Recovery therefore cannot
miss an acquisition in flight, and failed callers never release ownership on
behalf of another process.

If creation fails after acquiring a claim, the selected node keeps that exact
claim until accepted startup work has drained. Unconfirmed drain or release
leaves a non-callable Catalog entry visible to recovery and later destroy
retries; caller cancellation alone never makes the Actor available to a new
owner. See [Actor lifecycle](actor.md#lifecycle).

If an owner leaves membership, new routing cannot use that incarnation.
Recovery inspects surviving `ActorActivationCatalog` snapshots and re-establishes
one authoritative owner. Incomplete recovery remains unavailable rather than
pretending that the Actor is absent.

### Actor Directory DHT

Actor Directory builds a deterministic hash ring from the exact `NodeReference`
values in one committed Membership view. Every Active node contributes 30
virtual partitions. An Actor id therefore has one directory partition owner;
it does not have a per-Actor database row or a fixed three-node replica set.

Only an applied lookup with no record confirms absence. An unavailable,
stale or inconsistent reply cannot complete a destroy request. A redirect
carries no record and triggers bounded routing retries. Successful acquisition
returns the exact proposal, while a conflict returns the incumbent claim.
Successful release returns no record. A release conflict must identify a
different claim. Activation IDs must be nonempty.

When Membership advances, each node installs the new ring and locks every hash
range whose owner changed before serving that range. A request using the old
view is redirected to the new owner and cannot write behind the lock. For two
consecutive views, the previous owner freezes the moved records and hands that
snapshot directly to the new owner. The receiver applies the records before it
acknowledges the snapshot. The source directory can stop while its RPC
connection is still open. It interrupts pending view and snapshot waits and
replies `Available=false` to reads or `Applied=false` to acknowledgements.
Caller cancellation still propagates. A missed acknowledgement cannot undo
an already committed transfer. It can only delay pruning the source snapshot.

A transport failure while reading that snapshot is retried while the transition
is current and the exact previous owner remains `Active`. It is not interpreted
as an empty range. If the previous owner leaves Membership before transfer succeeds, the receiver
switches to activation-catalog recovery and remains fail-closed on conflicts.

Both snapshot paths reject stale Membership views, incomplete pages and
records outside the requested cluster or range. Each source sends Actor IDs
in strictly increasing ordinal order across page boundaries. Duplicates or
reordered IDs invalidate the entire read. A partition can report claims for
many hosts. An activation catalog can only report its own process incarnation.
It excludes stale records from earlier incarnations of that node before
counting. A mismatched host on the wire invalidates the whole read.
The receiver restarts a failed read from offset zero and keeps the affected
range unavailable until recovery completes.

Every snapshot page declares the total record count. The receiver verifies one
consistent total across the sequence and requires the final page to end exactly
at that total, so a truncated final page cannot masquerade as a complete empty
snapshot.

Activation-catalog recovery also assigns each paged read a snapshot id. The
source captures and retains one ordered claim set for that id until the final
page, so Actor creation or removal between pages cannot shift offsets and
silently omit a claim. Retention is bounded; an evicted or view-mismatched
session is reported unavailable and the receiver restarts the whole read.

If a view was skipped or the previous owner cannot supply its snapshot, the new
owner rebuilds the range from the exact Catalog entries of all surviving Active
nodes. Two different live claims for the same Actor are treated as a
conflict and the range remains unavailable. The directory never guesses that a
failed recovery means “Actor not found.”

Each partition owns one transition worker and at most one pending target view.
A newer view replaces the pending target and cancels an obsolete in-flight
transition; the worker waits for that transition to exit before starting the
latest target. Superseded results cannot modify the current view. Pending views
do not accumulate task chains or range locks, including when ring ownership is
unchanged. A superseded or failed transition makes the latest target recover
its entire owned range from surviving activation catalogs. Necessary handoff
snapshots remain subject to the existing acknowledgement and retention rules.

An incomplete range is never advertised as a valid empty snapshot. Ranges
moving away after a failed or superseded transition are reported unavailable
so their new owners also recover from activation catalogs. This prevents rapid
Membership changes from turning an interrupted handoff into apparently
successful empty handoffs.

Directory shutdown rejects new view installation, cancels transition work and
waits for every partition worker before reporting completion. An expired host
shutdown deadline reports cancellation; it does not report unfinished work as a
successful stop. Cancellation alone does not release a range as usable.

Every mutation is conditional on `NodeReference + ActorActivationId`. A delayed
release from an old activation cannot delete its replacement, and a process
restart cannot inherit claims from the previous process incarnation. Calls may
cache that exact proof, but must invalidate it when Membership or directory
evidence changes.

For delegated cleanup, call `IActorDirectory.ReleaseClaimAsync` with the
Actor ID, owner reference and activation ID saved at acquisition. The directory
checks the pair under the same lock that removes the record. Absence succeeds.
A different claim returns false. The caller, the directory partition owner and
the Actor host may all be different processes. The last node can complete
release on an empty ring only for its own confirmed Stopping incarnation.

The built-in `ReleaseAsync(actorId, activationId)` overload uses the confirmed
local incarnation. Migrate callers that act for another host to
`ReleaseClaimAsync`. Custom directories and decorators must implement or
forward that operation before upgrading. Its default implementation reports
an unavailable directory. Never substitute the current owner from a lookup
for the original owner of a retiring activation.

The location record is framework state, not application persistence. Product
state should be loaded and saved by Actor behavior using application-owned
storage.

### Default And Custom Placement

The default selector deterministically spreads actors across compatible Active
nodes. Custom placement may filter or rank candidates, but it cannot make a
Joining, Stopping, Dead, or descriptor-incompatible node eligible.

## Session Ownership And Notification Routing

A Game Session belongs to the exact gateway `NodeReference` which accepted
it. Session ids contain an opaque locator so another node can route a
notification to that gateway without scanning all nodes.

Before sending, routing verifies that the exact gateway incarnation is still
Active. A restarted gateway with the same `NodeId` does not inherit old
in-memory sessions. Reliable-push replay remains bounded by the configured
resume window and targets the original gateway incarnation.

## Agar Gameplay Endpoints

For SDK registration, Collector setup, dashboards, and operational checks,
follow [cluster monitoring](./observability.md#opentelemetry-setup).

The Agar sample demonstrates the intended separation:

- `gateway-1` accepts client login and matchmaking;
- `data-1` hosts user, matchmaking, and leaderboard Actors and owns business
  PostgreSQL/Redis clients;
- `battle-1` hosts room Actors;
- all three game servers share one Redis Membership Table;
- OpenTelemetry flows to the monitoring node and does not participate in
  membership decisions.

See [Game.Unity.Agar](../samples/Game.Unity.Agar/README.md) for commands and the
full deployment topology.

## Performance Boundaries And Risks

Actor activation with initialization arguments and exact readiness confirmation
use lifecycle RPC method 20. The older Create and Destroy method identities remain
unchanged. Initialization arguments travel in the request, never Directory records;
the selected owner applies them only during new activation. An unsupported method
fails explicitly on older nodes. Directory ownership can precede ActorStart completion,
so Ensure confirms readiness at the exact owner before returning. See
[Actor initialization input](actor.md#initialization-input) for input and retry rules.

- Table refreshes and probes are periodic, not on every gameplay request.
- Probe fan-out is bounded by `MonitoredNodes` and `IndirectProbes`.
- Descriptor and state mutations use CAS and may retry under contention.
- A PostgreSQL outage pauses joins, replacement, and eviction.
- A too-aggressive probe interval can create false suspicion during pauses or
  overload; defaults favor stability over instant eviction.
- Actor routing still depends on the Actor Directory completing the affected
  range transition; an incomplete transition fails closed.

For tens or hundreds of nodes, keep the probe ring bounded and run PostgreSQL
as production infrastructure with backups, connection limits, and monitoring.
Do not switch to all-to-all probing to reduce detection time.

## Startup And Shutdown

Before node startup, host Build checks the initial Hotfix contracts and local
component graph, runs role-filtered `ComponentConfigureServices` and initializes
root-owned resource factories. Component lifecycle and ownership
are defined in [Hotfix Components](./hotfix/components.md).

Node startup order:

1. activate the prepared Hotfix, validate the resulting registrations and
   start role-selected components;
2. bind node-to-node RPC, verify the exact cluster BuildTag, and join the
   Membership Table as `Joining`;
3. verify two-way connectivity and run recovery participants;
4. become control-plane `Active` with no business descriptors;
5. install the Actor Directory view and create role-selected Startup Actors;
6. prepare and confirm the complete Actor descriptors with admission still
   closed. The standard host runs this step after the application's hosted
   startup callbacks when using the default serial order;
7. after all hosted startup callbacks have succeeded, open admission, become
   Ready for client traffic and record the startup message. The publication
   boundary is the [host's ApplicationStarted signal](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host#ihostapplicationlifetime).
   Put required, fallible initialization in hosted startup methods. Callbacks
   observing the started notification do not participate in startup validation.

`Active` proves that the node participates in cluster coordination. It does not
mean the node can already execute game requests. The empty-descriptor step
prevents another node from routing business work into a half-started process.

Graceful shutdown reverses the safety boundary:

1. become NotReady, close admission, and drain admitted work;
2. publish `Stopping` so new placement cannot choose this node;
3. stop Startup Actors, then ask the authoritative `ActorActivationCatalog` to
   retire every remaining local activation while Actor Directory and cluster
   transport are still available;
4. stop Actor Directory, publish `Dead`, and stop the node-to-node listener;
5. wait for Hotfix generation leases, run the latest component Stop hooks in
   reverse recorded activation order, then clean up and retire the generations;
6. dispose root-owned State and stable resources with the host provider.

The admission gate observes the host's stopping signal directly, including
while application callbacks are blocked. On a direct `StopAsync`, the standard
host permanently closes the gate before waiting for a Hotfix publication or
application shutdown callbacks. An in-progress reload can finish. It cannot
reopen admission. Custom hosts using `AddLakonaGameServer` should signal
`StopApplication` before awaiting their own shutdown logic.

The first drain includes accepted Actor work that is still queued or executing,
even when a post has returned or the caller has canceled or timed out its wait.
The Actor callback releases admission only after execution finishes or fails;
only work rejected before acceptance releases it on the submitting path.

Once all configured RPC listeners are listening, a terminal failure in any one
of them closes distributed-work admission and requests host shutdown.
Standard Game client endpoints reject new business RPCs on existing connections
with `NodeUnavailable`. Framework handshake and recovery control requests
continue through their normal checks. Cluster RPC and custom RPC endpoints
use their own request admission rules.
The node withdraws from Membership through the same shutdown sequence.
`LakonaGameServer.RunAsync` propagates the original listener failure after
cleanup. Callers that own a host built with `LakonaGameServer.BuildAsync` can
observe `ApplicationStopping` and must stop and dispose their host.

The separation between `Stopping` and `Dead` is intentional. `Stopping` removes
the node from new routing before cleanup starts. Directory and transport stay
alive long enough for deactivation hooks and exact route release; only after
that work finishes may Membership declare the incarnation `Dead`.

Hosts can retain the root service `ClusterShutdownStatus` before disposal and
read its immutable `Current` snapshot after stopping. `AdmissionClosed` and
`Reason` describe the local fence and its first cause. They do not establish
that existing work has finished. The gate makes one terminal `Drain` decision
for normal shutdown, descriptor withdrawal and final Membership cleanup. A
completed drain permits a `Stopping` attempt. A timeout, cancellation or drain
failure keeps the node locally fenced and prevents both graceful table writes.
Returning a late lease cannot change that decision. Failure detection and
same-name recovery remain independent ways to retire an old incarnation.

`Stopping` and `Dead` separately report
`NotAttempted`, `Unknown` or `Confirmed`. A lost response can leave the result
unknown even when storage accepted the write. An unconfirmed withdrawal cannot
authorize a final `Dead` write or the last-owner release exception.
Membership records the verified transition and the exact local stopping
identity before publishing completion telemetry. A failing logger, meter or
trace listener cannot grant or revoke this evidence.

The built-in `IClusterNodeDescriptorRefresher.MarkUnavailableAsync` closes
admission locally. Its return alone gives no durable handoff guarantee.
The structured withdrawal log includes the reason and both publication
outcomes. The existing `RunAsync` exit code describes host completion only.
An operator must check the shutdown evidence or the exact durable row before
treating an exit as a confirmed handoff.

The routing snapshot omits Stopping members. The local identity records a
successful Stopping commit separately; absence from the snapshot is not proof
of graceful shutdown. If the last Active owner leaves, only release by an
incarnation with this confirmed local Stopping evidence can finish without a
Directory owner. Its claims cannot survive into later views because transfer
and recovery accept Active hosts only. Lookup and acquire still fail on the
empty ring. When Active owners remain, release still uses the normal exact
conditional operation and reports transport or Directory failures.

The node lifecycle is single-use: a process may start it once and stop it once;
recovering from a failed start requires a new process. A stage owns cleanup as
soon as its start method is entered, so a stage which fails halfway through is
still stopped together with every earlier stage. Shutdown always attempts every
entered stage in reverse order. A canceled shutdown token is passed to each
stage as its deadline signal, but it does not prevent cleanup from starting or
skip the remaining stages; non-cancellation failures are reported together
after all cleanup has been attempted.

An abrupt exit cannot publish those transitions. Probe failures and committed
suspicion votes eventually mark the old incarnation `Dead`; an immediate
replacement with the same `NodeId` can also atomically fence it during join.

Each active node monitors only its deterministic probe targets. A failed direct
probe is followed by indirect probes through other active nodes; any success
resets that exact incarnation's consecutive-failure count. Counts are keyed by
the full `NodeReference`, so restarting the same node id never inherits failures
from its predecessor. Defunct-row cleanup is also assigned deterministically to
one active node per committed view, avoiding the same database scan on every
member of a large cluster.

## In-process TestCluster

`Lakona.Game.Testing` runs several real Lakona Generic Hosts inside one test
process. Every node gets a separate dependency-injection container and executes
the normal node lifecycle, Membership, Actor Directory, activation catalog,
and cluster RPC stack. The package supplies two test-only boundaries:

- one shared in-memory Membership Table, replacing the production PostgreSQL
  table;
- one in-memory cluster transport whose links can be partitioned and healed.

The network control supports both two-way partitions and one-way link blocks.
Use `cluster.Network.Partition(source, target)` and `Heal(source, target)` for
both directions, or `BlockOneWay(source, target)` and `HealOneWay(source, target)`
for directed faults. `BlockedLinks` exposes a stable snapshot for assertions.
One-way faults are useful for checking that request and reply paths fail
independently instead of assuming every network failure is symmetric.

The Membership-view control can pause one node's observation while the shared
table and other nodes advance. Tests can wait until the node is provably behind
and until an expected number of waits have reached a newer view hidden by the
pause before releasing it. This creates deterministic request-during-propagation
coverage rather than relying on scheduler timing to happen to expose the interval.
Use `cluster.MembershipViews.Pause(nodeId)` and
`WaitUntilBehindAsync(nodeId)` to enter that window; call `Resume(nodeId)` in a
`finally` block so the test releases the paused observation even on failure.

`GetBlockedWaiterCount(nodeId)` and `WaitForBlockedWaiterCountAsync(nodeId, minimum)`
observe cumulative arrivals in that pause, not the number still blocked.
Canceled waits remain counted, `Resume` preserves the count for inspection,
and the next `Pause` resets it to zero. The threshold wait requires a paused
node. Bound the wait with a cancellation token if the threshold might never be
reached. Membership readers already waiting when the pause starts observe the
same held view as later readers. Each control wait belongs to one pause. Resume,
node replacement, or node disposal cancels unmet control waits. Reaching a
threshold completes that wait even if another pause starts immediately.

`StartAsync` accepts a single full startup with no active nodes. It serializes
lifecycle operations until all nodes start and membership converges. A failed
attempt rolls back its own nodes, including cancellation during convergence.
A rejected duplicate attempt leaves running nodes intact. For a new specification,
`StartAdditionalNodeAsync` publishes the registration only after startup succeeds.
On failure, retry with the same API. A failed host receives its normal shutdown
budget to withdraw membership before disposal. Stop and disposal failures are
reported together with the original startup error.

Convergence timeout diagnostics include every node's current Membership view
and the directed links blocked by the test. During whole-cluster disposal,
nodes with live Actors drain before nodes that only provide cluster services;
the remaining nodes converge between stops so Directory ownership stays
available until the last activation has released its route. Cleanup continues
across node or hosted-service failures and reports all collected errors.

An application test can call `UseHotfixAssembly` for each node that hosts game
logic. TestCluster then scans the same generated Hotfix registrations used by a
real server, advertises only the Actors allowed by that node's roles, and lets
the test call them through `ActorAccess`. This exercises placement, Directory
lookup, remote RPC, mailbox dispatch, and activation uniqueness together; it
does not replace those layers with test doubles.

`cluster.Node(id).Services` is the stable root provider. Resolve Hotfix-owned
services from the active generation with a lease:

```csharp
using var lease = cluster.Node("data-1").Services
    .GetRequiredService<IHotfixRuntimeAccessor>().AcquireCurrent();
var actors = lease.Services.GetRequiredService<ActorAccess>();
```

Dispose the lease before stopping the node. `UseHotfixAssembly` requires a
file-backed Hotfix assembly and its matching ServerApp. The test node reads the
generated App marker, checks that the file still matches the loaded module, and
validates the DLL in a temporary collectible load context using the host's
required contracts, dispatch boundary checks and component rules. Configuration
hooks run only on the already loaded types. Use [full host tests](contributing/testing.md#full-application-host-tests)
to exercise reload publication and rollback.

This makes node join, graceful stop, abrupt stop, restart with a new
incarnation, role-specific configuration, and membership convergence practical
inside ordinary integration tests. It does not replace tests for PostgreSQL
transactions, real network stacks, TLS, separate process death, or deployment
configuration.

External product dependencies remain application concerns. A test fixture may
start PostgreSQL, MySQL, Redis, or another disposable resource and inject its
connection string into selected nodes with `ConfigureNodes`. Keeping that
lifecycle outside TestCluster prevents the cluster API from accumulating a
special adapter for every database and lets one expensive dependency be shared
across many short-lived cluster tests.
