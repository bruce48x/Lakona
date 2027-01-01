# Cluster

Lakona uses the same Actor programming model on one node and across a
cluster. A game can start with all roles in one process and later run
gateways, matchmaking, and battles on separate nodes. The game decides
where each Actor type may run. Lakona tracks which process owns each live
Actor and routes calls to that instance.

The distinction between **absent** and **unavailable** matters. A match
coordinator can create a room when the Actor Directory confirms its
absence. If recovery has left ownership unresolved, creating another copy
could let two rooms accept the same player. Lakona keeps the affected
route unavailable until it can establish ownership.

For a running cluster, start with [failure scenarios](#failure-scenarios-and-recovery).
For a new deployment, see [Membership providers](#providers)
and the [node lifecycle](#node-lifecycle).

## From One Process to a Cluster

### Single-Node Development

A node is one .NET process. Run all the game's
[node roles](configuration.md#node-roles-and-actor-hosting)
in that process with the default `Memory` Membership Table. The node still
joins, publishes its capabilities, and runs the Actor Directory. A routed
call to a local room goes to the local Actor mailbox.

```mermaid
flowchart LR
    C["Game client"] --> G
    subgraph N["single-1"]
        G["Gateway"] --> D["Users and matchmaking"]
        D --> B["Rooms"]
    end
```

### Multi-Node Deployment

Give each process a unique `Lakona:Node:Id`, a reachable
`Lakona:Cluster:Endpoint`, and the roles it serves. All nodes in the
environment use the same external [Membership provider](#providers)
and store, an identical [BuildTag](deployment.md), and a compatible
[cluster protocol](#cluster-rpc-composition). See
[Cluster configuration](configuration.md#cluster) for registration and settings.

The [room example](actor.md#your-first-actor) uses the same call in both
deployments. The room must already exist.

```csharp
var reply = await actors.Route<RoomActor>(roomId).CallAsync(
    static behavior => behavior.JoinAsync,
    request,
    cancellationToken);
```

When another node owns the room, the call crosses the network. This adds
latency and the possibility that a reply is lost after the room changed.
Use `Local` only when the caller has proved local ownership. See
[Distributed Actor Calls](#distributed-actor-calls) for the failure rules.

### Gateway, Data, and Battle Example

The [Agar Compose file](../samples/Game.Unity.Agar/docker-compose.yml)
shows both layouts. In its three-node deployment the client uses WebSocket
for login and matchmaking requests and a separate KCP connection for
realtime battle traffic. Node-to-node calls use cluster RPC in either case.

```mermaid
flowchart TB
    C["Game client"] -->|WebSocket| G["gateway-1"]
    C -->|KCP| B["battle-1"]
    G <-->|Cluster RPC| D["data-1"]
    D <-->|Cluster RPC| B
    G <-->|Cluster RPC| B
    G -.-> M[("Redis Membership Table")]
    D -.-> M
    B -.-> M
    D --> S[("Application data")]
```

- `gateway-1` accepts login and player requests.
- `data-1` hosts user, matchmaking, and leaderboard Actors and owns the
  application's PostgreSQL and Redis clients.
- `battle-1` hosts room Actors and accepts battle requests.

All three use the same Redis Membership Table. OpenTelemetry sends data
to a separate monitoring node, which takes no part in membership decisions.
See [Game.Unity.Agar](../samples/Game.Unity.Agar/README.md) for commands
and [cluster monitoring](observability.md#opentelemetry-setup) for SDK,
Collector, and dashboard setup.

## Architecture Overview

### Cluster Responsibilities

| Component | Question it answers |
| --- | --- |
| Membership | Which exact processes are active in the cluster? |
| Placement | Which eligible node should host a new Actor? |
| Actor Directory | Which node and activation own this Actor? |
| Routing | Does the target still match the ownership and membership evidence? |
| Actor runtime | Which local mailbox can admit and execute the work? |
| Session routing | Which gateway owns this Game Session? |
| Application storage | What game data survives the loss of a process? |

### Control Plane and Game Traffic

One shared Membership Table is the authority for cluster membership.
The provider serializes table creation and conditional updates. Game
servers do not elect a leader, replicate a consensus log, or discover
each other through a separate peer discovery protocol.

Nodes read committed snapshots into memory. Placement uses the snapshot
to find candidates. The Actor Directory maintains its own location records
and recovery protocol. Routing checks both sources before admitting a
remote call. A gameplay request does not require a Membership Table read
on every call.

```mermaid
flowchart LR
    T["Membership Table<br/>Joining / Active / Stopping / Dead"]
    M["Local membership snapshot"]
    P["Actor placement"]
    A["Actor Directory<br/>exact owner + activation"]
    R["Cluster route validation"]

    T -->|"ordered reads"| M
    M -->|"Active candidates"| P
    P -->|"propose ownership"| A
    M -->|"NodeReference + view"| R
    A -->|"activation id"| R
    R --> B["Target Actor mailbox"]
```

The table stores framework metadata. Neither the table nor the Directory
stores Actor state. A game can use external business storage independently
of its choice of Membership provider.

### Distributed Identity

A readable name can outlive its owner. If `battle-1` restarts at the same
address, the new process must reject traffic addressed to the old one.
Recreating a room in the same process requires a separate check.

```mermaid
flowchart TB
    C["ClusterIncarnationId<br/>one membership-table lifetime"]
    N["NodeReference<br/>cluster + NodeId + NodeIncarnationId"]
    A["Actor activation<br/>ActorId + owner + activation id"]
    Q["One invocation<br/>invocation id + membership view + TTL"]
    C --> N --> A --> Q
```

| Identity | Lifetime and purpose |
| --- | --- |
| `BuildTag` | Application compatibility identity shared by all nodes in one Membership store, such as `Release1`. |
| `ClusterIncarnationId` | Random identity created with the Membership metadata. Recreating the store fences the old cluster. |
| `NodeId` | Operator-assigned deployment slot, such as `battle-1`. |
| `NodeIncarnationId` | Random identity for a single process lifetime. |
| Membership generation | Increasing number allocated once per process incarnation. Orders replacements without comparing clocks. |
| `NodeReference` | Exact combination of cluster identity, node ID, and process incarnation. |
| `MembershipViewId` | Monotonically increasing version of the committed table. Identifies the view that selected a route. |
| `ActorActivationId` | Identity of one live Actor instance. Changes when the Actor is recreated. |

A request also has an invocation ID and a remaining time to live (TTL).
The [request lifetime](#distributed-identity-and-request-lifetime) is
independent of how long the target activation lives.

## Cluster Membership

### Membership Table

Each process reads and updates the same table. A structural change uses
compare-and-swap (CAS) against the versions the writer observed. A stale
writer must reread the table before trying again. The table stores node
identities, states, endpoints, capability descriptors, liveness timestamps,
and suspicion votes.

The first node establishes the exact `BuildTag`. A mismatch stops a new
process before its `Joining` row is visible. There are no compatibility
ranges or per-Actor exceptions. The Hotfix version identifies one
reloadable package generation. Compatible Hotfix versions can coexist
during a rolling update only with the same BuildTag.

For installation and grants, see [Membership providers](#providers).
For conditional writes and heartbeat races see
[Membership Transactions](#membership-transactions).

### Member States

```mermaid
stateDiagram-v2
    [*] --> Joining
    Joining --> Active: connectivity and recovery complete
    Joining --> Dead: startup abandoned, expired or replaced
    Active --> Stopping: graceful shutdown
    Active --> Dead: failure confirmed or replaced
    Stopping --> Dead: shutdown completes or replaced
    Dead --> [*]
```

Only `Joining` and `Active` rows appear in normal routing snapshots.
`Joining` makes a process visible for coordination. Only compatible
`Active` members can be selected for new placement. `Stopping` withdraws
the member from routing while leaving a record for cleanup. `Dead` is
final. A process restart creates a new incarnation.

<a id="formation-admission-and-identity-conflicts"></a>

### Joining the Cluster

```mermaid
sequenceDiagram
    participant N as New process
    participant T as Membership Table
    participant P as Active peers

    N->>T: allocate generation with BuildTag
    T-->>N: accept exact match or reject mismatch
    N->>T: insert or replace Joining row by CAS
    T-->>N: committed table version
    N->>P: direct probe each current Active peer
    N->>P: ask peer to probe this Joining process
    N->>N: recover framework-owned state
    N->>T: CAS Joining to Active without business descriptors
    T-->>N: committed Active view
    Note over N: Directory and Startup Actors must still start
```

The joining node checks both directions with each current `Active` peer.
A successful table write alone says nothing about reachability of the
advertised endpoint. If either direction fails, joining waits for
connectivity unless the old peer can be declared defunct.

Only a failed **direct** probe plus an expired `IAmAliveTime` permits
startup to clear a stale Active row. An unknown probe result or a failed
reverse probe alone cannot evict the peer. This lets a cluster recover
from a complete crash without treating slow storage as proof of death.

Only a confirmed local join establishes this process's `NodeReference`.
The first Directory view, Startup Actor affinity operations, and local
Startup Actor dispatch all check that identity. A missing or conflicting
incarnation cannot claim the local slot by name. Standalone Actor hosting
requires no cluster join.

#### Joining Heartbeats and Reclamation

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

### Node Identity and Replacement

Only one non-`Dead` row may use a given `NodeId`. A process with a higher
table-allocated generation can atomically mark the previous incarnation
`Dead` and insert its replacement. The displaced process fences itself
when it observes the change through a table read or a newer request view.
Reusing node IDs across a full restart needs no manual row cleanup.
Running two live processes intentionally under one ID is an operator error.

Generation allocation happens once per process incarnation, outside the
startup retry loop. Failed or canceled allocation ends startup, even if
storage committed but the response was lost. Start a fresh process in that
case. Gaps in the sequence are harmless.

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

### Membership Views

Each structural commit advances the table view and the affected row
version together. Heartbeat writes update only `IAmAliveTime`, the
low-frequency evidence of table contact. They leave the view unchanged.

A version gossip message asks a peer to fetch the latest committed view.
It cannot install a row. Nodes apply snapshots monotonically and validate
their own identity during refresh, whether triggered by gossip, probes,
Directory catch-up, or scheduled maintenance.

### Capacity Limits

Membership v1 admits at most 1,024 `Joining` and `Active` members. The shared
join manager checks the projected count before inserting or replacing a row,
then commits against that same table version. A concurrent structural change
forces a reread and another capacity check. Replacing a `Joining` or `Active`
incarnation uses its existing slot. Replacing `Stopping` or restarting `Dead`
requires a free slot. Neither historical `Dead` rows nor `Stopping` rows count
toward this routing limit. Confirmation of an already committed exact Joining
row is not a new admission, including after a lost write response.

Capacity exhaustion raises `ClusterMembershipFencedException` before the member
write and ends startup without retrying. Once a slot is free, restart the rejected
process. Its allocated generation is not reused or rolled back. The existing
snapshot size check remains a defensive invariant. Upgrade all joining processes
to receive this admission check. Direct writes through `IMembershipTable` must
preserve the same invariant.

## Node Lifecycle

### Startup and Recovery

Before node startup, host Build checks the initial Hotfix contracts and local
component graph, runs role-filtered `ComponentConfigureServices` and initializes
root-owned resource factories. Component lifecycle and ownership
are defined in [Hotfix Components](./hotfix/components.md).

The node starts in this order.

1. Activate the prepared Hotfix, validate registrations, and start
   role-selected components.
2. Bind node-to-node RPC, verify the cluster BuildTag, and
   [join as `Joining`](#joining-the-cluster).
3. Verify two-way connectivity. Each recovery participant must rebuild
   its framework-owned state against the committed snapshot.
4. Commit `Active` with empty Actor host and Startup Actor descriptors.
   Start the Membership table-contact safety window.
5. Install the Actor Directory view and create the local Startup Actors
   selected by role.
6. Prepare and confirm the complete Actor descriptors with admission still
   closed. The standard host runs this step after the application's hosted
   startup callbacks when using the default serial order.
7. After all hosted startup callbacks have succeeded, open admission, become
   Ready for client traffic and record the startup message. The publication
   boundary is the [host's ApplicationStarted signal](https://learn.microsoft.com/en-us/dotnet/core/extensions/generic-host#ihostapplicationlifetime).
   Put required, fallible initialization in hosted startup methods. Callbacks
   observing the started notification do not participate in startup validation.

### Membership, Admission, and Readiness

**An `Active` node can still be starting.** The node must participate in
cluster coordination before its local Actors are ready. Publishing empty
capabilities at first keeps other nodes from choosing it for game work
during that interval.

| Signal | What it establishes |
| --- | --- |
| Membership `Active` | This process incarnation participates in cluster coordination. |
| Actor descriptors | Peers can see which Actor types and Startup replicas this node offers. |
| Admission gate | The local process allows new distributed work, subject to request validation. |
| Readiness | The host has completed startup and reports that it can serve client traffic. |

The gate stays closed through descriptor preparation and startup callbacks.
It closes permanently on shutdown or terminal fencing. Client and application
HTTP readiness reflect loss of admission.
See [Guardrails](guardrails.md#readiness-scope).

### Graceful Shutdown

The node first stops accepting work. It keeps the Directory and cluster
transport alive until the local Actors have released their claims.

1. Mark the node NotReady, close admission, and drain admitted work.
2. Publish `Stopping` to remove the node from new placement and routing.
3. Stop Startup Actors. Retire every remaining local activation through
   `ActorActivationCatalog` while its dependencies are still available.
4. Stop the Actor Directory, finish Membership workers, publish `Dead`,
   and stop the node-to-node listener.
5. Wait for Hotfix generation leases. Run the latest component Stop hooks
   in reverse activation order, then clean up and retire generations.
6. Dispose root-owned State and stable resources with the host provider.

The admission gate observes the host's stopping signal directly, including
while application callbacks are blocked. On a direct `StopAsync`, the standard
host permanently closes the gate before waiting for a Hotfix publication or
application shutdown callbacks. An in-progress reload can finish. It cannot
reopen admission. Custom hosts using `AddLakonaGameServer` should signal
`StopApplication` before awaiting their own shutdown logic.

The first drain includes accepted Actor work that is still queued or executing,
even when a post has returned or the caller has canceled or timed out its wait.
The Actor callback releases admission only after execution finishes or fails.
Only work rejected before acceptance releases it on the submitting path.

The routing snapshot omits Stopping members. The local identity records a
successful Stopping commit separately. Absence from the snapshot is not proof
of graceful shutdown. If the last Active owner leaves, only release by an
incarnation with this confirmed local Stopping evidence can finish without a
Directory owner. Its claims cannot survive into later views because transfer
and recovery accept Active hosts only. Lookup and acquire still fail on the
empty ring. When Active owners remain, release still uses the normal exact
conditional operation and reports transport or Directory failures.

#### Confirming Shutdown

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

### Startup and Shutdown Failures

A process can start and stop its node only once. Recovering from a failed
start requires a new process. A stage owns cleanup as
soon as its start method is entered, so a stage which fails halfway through is
still stopped together with every earlier stage. Shutdown always attempts every
entered stage in reverse order. A canceled shutdown token is passed to each
stage as its deadline signal, but it does not prevent cleanup from starting or
skip the remaining stages. Non-cancellation failures are reported together
after all cleanup has been attempted.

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

An abrupt process exit skips the graceful transitions. Peers can mark
the old incarnation `Dead` once they have sufficient evidence, or a new
process in the same slot can replace it during join. Persistent network
uncertainty can delay failure detection indefinitely.

<a id="sticky-actor-placement"></a>

## Actor Placement and Ownership

### Placement Candidates

The game declares the role that can host each Actor type. A node publishes
its actual capabilities after local startup. Placement considers only
`Active` members whose descriptors match the Actor and placement policy.
For example, a gateway may request creation of a room even if only
`battle` nodes can host it.

### Default and Custom Placement

The default selector deterministically spreads Actors across compatible
`Active` nodes. A custom policy can filter or rank those candidates. It
cannot admit a `Joining`, `Stopping`, `Dead`, or incompatible node.

Placement selects a candidate for creation. It never moves a running room
to a different host simply because a new node joined.

### Activation Ownership

The candidate becomes authoritative only after the Actor Directory commits
the exact owner and activation. Choosing a node reserves nothing.

1. Placement proposes `ActorId + NodeReference + ActorActivationId`.
2. The target creates a non-callable `Creating` entry in its local
   `ActorActivationCatalog` before acquiring the Directory claim. Recovery
   can now see an acquisition in progress.
3. The target opens mailbox admission only after ownership and
   `[ActorStart]` succeed. A clustered ensure confirms readiness at that
   exact activation. The Directory record alone cannot prove readiness.

If creation fails after acquiring a claim, the selected node keeps that exact
claim until accepted startup work has drained. Unconfirmed drain or release
leaves a non-callable Catalog entry visible to recovery and later destroy
retries. Caller cancellation alone never makes the Actor available to a new
owner. See [Actor lifecycle](actor.md#actor-lifecycle).

The failed caller never releases another process's claim. After an owner
leaves Membership, routing cannot use that incarnation. Recovery consults
surviving activation catalogs. An incomplete recovery leaves the affected
range unavailable.

### Startup Actor Affinity

A [Startup Actor group](actor.md#startup-actors) runs one stateful replica
on each eligible node. A business key selects one of those replicas. For
example, requests for the same matchmaking queue must reach the same
replica even when a new matchmaking node joins.

There are three distinct responsibilities.

| Responsibility | What it owns |
| --- | --- |
| Affinity shard owner | The binding from a business key to an exact replica node. |
| Replica node | The local Startup Actor, its game state, and a record of the binding it retained. |
| Actor Directory | The replica's current activation and exact owner. |

Changing the node responsible for an affinity shard need not move a queue.
A new binding follows these steps.

1. Look up the affinity using the Actor name, the Actor and key type
   identities, and the serialized business key. The Hotfix version is
   outside that identity.
2. For an unbound key, the default selector uses rendezvous hashing.
   A custom selector must return one of the compatible candidates it
   received. The shard owner reserves an exact target and an affinity
   generation. A pending reservation alone cannot authorize delivery.
3. The target records that binding in its local affinity catalog. The
   shard owner verifies the exact target and generation, checks that
   ownership is still valid, and confirms the reservation. Concurrent
   calls can finish the same reservation without creating a second owner.
4. Resolve the replica's existing activation through the Actor Directory.
   Check the exact owner, Active membership, and compatible Startup
   descriptor again before dispatch. Only replica startup can acquire a
   missing claim. A caller cannot recreate it from a stale descriptor.

If the retention reply is lost, a later request can confirm the same
reservation. A delayed confirmation cannot overwrite a newer binding.
Adding nodes, changing load or selector ordering, or publishing compatible
Hotfix code leaves an existing binding in place.

Withdrawing the descriptor or publishing an incompatible one pauses calls
while the exact target remains a member. Restoring it can resume calls to
the same replica. A timeout alone never authorizes another owner. Once a
committed view removes the exact target, selection can bind a replacement
at a higher generation when the old record survives. This protects
ownership. The application must recover any lost in-memory queue state.

See [Affinity Shard Recovery](#affinity-shard-recovery) for the distinction
between a lost reply and a lost reservation.

## Actor Directory

### Actor Directory DHT

Actor Directory builds a deterministic hash ring from the exact `NodeReference`
values in one committed Membership view. Each Active node contributes 30
virtual partitions to this distributed hash table (DHT). Each Actor ID maps
to one directory partition owner. The design requires neither a database
row per Actor nor a fixed three-node replica set.

The node responsible for a directory partition answers location queries.
The node in a location record runs the Actor. Moving a directory partition
therefore moves routing metadata without moving the live Actors it describes.

### Ownership Records

Every mutation is conditional on `NodeReference + ActorActivationId`. A delayed
release from an old activation cannot delete its replacement, and a process
restart cannot inherit claims from the previous process incarnation. Calls may
cache that exact proof, but must invalidate it when Membership or directory
evidence changes.

The Directory stores only location metadata. Actor Behavior loads and
saves game state through application-owned storage.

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

### Partition Handoff

When Membership advances, each node installs the new ring and locks every hash
range whose owner changed before serving that range. A request using the old
view is redirected to the new owner and cannot write behind the lock. For two
consecutive views, the previous owner freezes the moved records and hands that
snapshot directly to the new owner. The receiver applies the records before it
acknowledges the snapshot.

If the read fails in transit while the transition is current and the
exact previous owner remains `Active`, the receiver retries. A failed
read never establishes an empty range. If the previous owner leaves
Membership before transfer succeeds, the receiver recovers the range
from surviving activation catalogs.

### Recovery and Conflicts

When a node skips a view or cannot obtain the previous owner's snapshot,
it rebuilds the range from the exact Catalog entries of all surviving
Active nodes. A failed or superseded transition forces recovery of the
entire owned range. Two different live claims for one Actor are a conflict.
The range stays unavailable until ownership is clear. A failed recovery
can never justify an `ActorNotFound` result.

See [Directory Transfer and Recovery](#directory-transfer-and-recovery)
for snapshot validation and worker lifetimes.

## Distributed Actor Calls

### Resolving a Route

On a cache miss, the caller asks the Directory for the current room
activation. The example assumes a remote room and a successful reply.

```mermaid
sequenceDiagram
    participant G as Gateway
    participant D as Actor Directory
    participant B as Battle node
    participant R as Room mailbox
    G->>D: Resolve room-42
    D-->>G: Exact owner and activation
    G->>B: Send request with view and remaining TTL
    B->>B: Validate node and activation
    B->>R: Admit JoinAsync
    R-->>B: JoinRoomReply
    B-->>G: Return result
```

A cached route can skip the lookup while its proof remains valid. It
cannot skip the receiver's checks. A local call still goes through the
target Actor's mailbox.

### Validating the Target

The receiver checks the exact `NodeReference` at ingress and again at
ownership-sensitive operations. Reusing a stable name or endpoint cannot
make a delayed request valid. The receiver must see its own incarnation
as `Active` and the target activation ID must match the `Valid` entry
in its local `ActorActivationCatalog`.

Validation and dispatch use the same Catalog entry. A delayed request
for activation A7 cannot pass validation and execute on replacement A8.
A rejected stale target proof returns `RouteNotFound` before admission.

### Distributed Identity and Request Lifetime

Each routed invocation carries the exact `NodeReference`, Actor activation
ID, Membership view, and remaining TTL. The sender converts its local
deadline to a duration before serialization. The receiver starts a new
monotonic countdown from that duration. Clock skew between machines
cannot expire a healthy request early.

A receiver with a newer view still validates the exact target. A receiver
behind the sender waits within the remaining TTL for its committed
snapshot to catch up, then repeats node and activation checks. If the
view does not arrive in time, the request expires before mailbox admission.

The receiver checks its monotonic
budget after decoding and again at mailbox publication, including after a wait
for capacity. A tell that expires before acceptance returns `Expired` with
`DefinitelyNotExecuted`. Expiry does not authorize an automatic routing retry.

Long TTLs use successive one-shot timers against the same monotonic deadline.
Each tick checks remaining time. A failure to schedule the deadline before
dispatch returns `ExecutionFailed` and `DefinitelyNotExecuted`, never `Expired`.
A later scheduling failure stops the wait without authorizing a retry.

The deadline timer signals cancellation. The invocation owner waits for
timeout callbacks before releasing the cancellation source. Callback and
logging failures during cleanup cannot replace the invocation outcome or
make it eligible for retry.

### Cancellation and Retries

Caller cancellation stops the local wait. It sends no remote cancellation
message. Once admitted, queued and running work continues even if the
receiver's TTL expires. A successful `PostAsync` transfers responsibility
to the target mailbox. Behavior methods receive no caller
`CancellationToken`. Model business cancellation as an explicit operation.

A timeout, cancellation, disconnect, or other failure after possible
execution leaves the result unknown. The runtime never retries such a
request automatically. It can invalidate a stale exact route, resolve it
again, and retry once only when the receiver or local Membership check
proves **this invocation** never entered the mailbox. A downstream lookup
failure cannot authorize replay of an accepted request, even for a call
to the same Actor.

A remote Behavior exception produces wire status `ExecutionFailed` and
an `ActorCallException` with status `Failed` at the caller. An unreachable
target node produces `NodeUnavailableException`. See
[Actor failure handling](actor.md#failure-handling).

## Session Ownership and Notification Routing

### Gateway Ownership

A Game Session belongs to the exact gateway `NodeReference` which accepted
it. Session ids contain an opaque locator so another node can route a
notification to that gateway without scanning all nodes.

### Cross-Node Notifications

Routing verifies that the exact gateway incarnation is still Active.
A publisher can query the session owner's committed serializer profile.
A relayed command carries that profile and the final business payload
encoded for the client endpoint. The cluster still uses its fixed
transport and serializer to relay the command.

### Reconnection and State Loss

A restarted gateway with the same `NodeId` cannot inherit sessions from
the previous process. Built-in recovery requires the original gateway
incarnation and an open resume window. With Reliable Push enabled, the
retained history must also cover the client's receive cursor. A replay
gap requires a state refresh. Losing the owner means the game must
re-establish its state from authoritative data. See
[Reliable Push and Resume](session.md#reliable-push-and-resume).

## Failure Detection and Fencing

### Direct and Indirect Probes

The table records membership decisions. Active nodes determine peer
reachability by probing a small, deterministic set of successors on a
hash ring.

```mermaid
flowchart LR
    A["node A"] --> B["node B"]
    B --> C["node C"]
    C --> D["node D"]
    D --> A
    A -. "also monitors next successors" .-> C
```

With the [default settings](configuration.md#cluster), each node monitors
three successors. Probe traffic grows roughly in proportion to node count.
On a direct failure the observer asks up to two other Active nodes to probe
the target, rotating helpers each round. Probe results refer to one exact
`NodeReference`. A restarted node inherits no failures from its predecessor.

| Result | Evidence |
| --- | --- |
| `Succeeded` | A direct probe succeeds or a helper confirms success. |
| `Failed` | A direct connection is refused, lost, or times out, or a helper reports a failed target probe. |
| `Unknown` (default) | A helper cannot be reached, a request is rejected, identity is unverified, a reply is missing, or a remote handler fails. |

A valid helper reply carries the target's probe result. Caller cancellation
propagates. `ProbeTimeoutSeconds` is the direct budget T. An indirect RPC
allows 2T and forwards T for the helper's target probe. The rest covers
forwarding and the reply. These are relative durations independent of
machine clock offsets and the helper's local timeout settings.

Once the exact local member leaves the serving view or loses membership,
late probes return `Unknown` and gossip cannot start another refresh. If a
peer-triggered refresh discovers replacement, the manager still fences the
old node. Its previous view cannot justify a successful probe. Other refresh
failures retain their normal error and cancellation paths.

### Suspicion Votes

A successful probe clears the consecutive failure count. After a direct
failure, at least one helper must report `Failed` and none may report
success for the round to count once. All-`Unknown` replies preserve the
count without creating or refreshing a vote. If there is no possible
helper, as in a two-node cluster, direct failures count. Having helpers
that cannot be reached does not trigger that fallback.

After three confirmed failed rounds by default, the observer commits
one suspicion vote. Helpers do not add votes on its behalf. A target
becomes `Dead` through suspicion only after enough distinct, unexpired
votes from current Active observers. The threshold is the smaller of
`VotesForDeath` and half the Active count rounded up. A vote timestamp
ahead of the deciding node's clock cannot cause early eviction. The
committing node gossips the new version so peers can refresh.

### Heartbeats and Table Contact

`IAmAliveTime` helps operators identify old rows and supports the
[startup check](#joining-the-cluster). A slow table heartbeat alone never
evicts a peer. The node also enforces an independent monotonic deadline
on its **own** table contact. Only successful table refresh, heartbeat,
or cleanup within the existing window renews it. Peer probes and gossip
cannot renew it.

### Network Partitions

Peer connectivity and access to Membership storage can fail separately.
A node can reach the table yet fail to reach a peer. Uncertain probes
can delay a death decision indefinitely. A node can also reach peers
while isolated from the table. It cannot use their responses to extend
its authority to work.

During a short table outage a node retries and can use its last committed
snapshot for known routes for at most `IAmAliveSeconds`. Membership
changes require storage. Nodes cannot form a smaller cluster from local
memory or elect a coordinator to override the table.

### Admission and Fencing

A node that discovers its exact row missing or `Dead`, loses its cluster
identity, or exceeds its table-contact window permanently closes admission
and withdraws readiness. The membership worker requests host shutdown so
application callbacks can wait for the discovering request to finish.
A late successful read cannot reopen the gate. Work admitted before the
fence follows the normal drain contract.

This limits how long a displaced but table-isolated process can accept
work. It guarantees in-process admission checks, not a real-time process
exit during scheduler starvation or suspension. See
[Background Workers and Safety Deadlines](#background-workers-and-safety-deadlines).

## Failure Scenarios and Recovery

### Failure Guarantees

| What happened? | Framework response | What the game or operator should do |
| --- | --- | --- |
| A node shuts down normally. | Close admission, drain work, retire Actors, and release claims before leaving. | Save business state according to the game's policy. |
| A battle process crashes. | Probe evidence or a replacement removes its incarnation from routing. Surviving catalogs can restore location records. | Recover lost room state from application storage. |
| A new process takes the same `NodeId`. | A higher generation replaces the old row. Old target proofs cannot authorize work on the replacement. | Check for accidental duplicate deployment slots. |
| A node is `Active` but offers no Actors. | It can participate in coordination while its local startup finishes. | Check readiness, roles, and descriptors before routing traffic. |
| The Membership store becomes unreachable. | Known routes may continue within the safety window. Expiry fences the node. | Restore storage access. Restart fenced instances. |
| A Directory range cannot complete recovery. | The range stays unavailable. An empty result cannot be assumed. | Resolve ownership or connectivity before treating an Actor as absent. |
| A Startup replica loses its descriptor. | Affinity stays with the live incarnation. Calls pause. | Restore compatible capabilities or plan an explicit migration. |
| An Actor reply times out. | Accepted work may still complete. | Reconcile the result before repeating a non-idempotent operation. |
| A gateway restarts. | Old in-memory Game Sessions and replay history are lost. | Re-establish sessions and reload authoritative state. |

### Application Responsibilities

The cluster protects ownership and rejects traffic that cannot be
validated. It cannot reconstruct a room's scores, undo an external write,
or prove that a timed-out reward was never granted. Decide which state
must survive process loss, how to restore it, and which operations need
business idempotency. For operational evidence see
[Verify and Troubleshoot](observability.md#verify-and-troubleshoot).

<a id="membership-providers"></a>

## Membership Storage

`Lakona.Game.Server` owns the Membership state machine. Each storage
provider implements the same atomic contract. Register external adapters
in `Server.App`. See the [configuration examples](configuration.md#cluster)
for package registration, connection names, and settings.

### Providers

| Provider | Scope | Provisioning |
| --- | --- | --- |
| [Memory](#memory) | One process | Built in. |
| [PostgreSQL](#postgresql) | Shared relational schema | Install the package SQL before startup. |
| [MySQL](#mysql) | Shared InnoDB tables | Install the package SQL with a dedicated connection. |
| [Redis](#redis) | One isolated hash | Provide durable storage and a key that cannot be evicted. |

### Memory

`Memory` is the default provider. Its scope is one process, so it is suitable
only for local single-node development and unit tests.

### Relational Installation

For both relational providers, stop all nodes using the schema before
running the packaged `membership.sql` with a deployment account. Game
servers never create or alter these tables. Give the runtime account
only the access it needs for schema checks and data operations.

Both relational installers preserve existing Membership data on reapplication.
They check the installation marker, required columns and unique live-member
index. A partial installation or incompatible marker requires operator action.
Verify the target environment and inspect the tables before deciding whether
to provision fresh Membership storage. Resetting it creates a new cluster
identity, so all nodes using the previous storage must be stopped first.

Local development may apply the same SQL with a development database owner
before starting game nodes. Business database schemas remain application-owned
and use the application's chosen migration process. Lakona's Membership SQL
never creates business tables.

### PostgreSQL

`Postgres` is supplied by the optional `Lakona.Game.Clustering.Postgres`
package. The application registers that Adapter in Server.App, while
`Lakona.Game.Server` retains the Membership state machine and has no Npgsql
dependency. The deployment schema includes the following objects.

- one singleton row in `lakona_membership_cluster` for the cluster incarnation,
  exact BuildTag, and global version.
- `lakona_membership_generation` for each stable node's highest committed
  generation within the cluster incarnation.
- `lakona_membership_member` for member rows, descriptors, liveness time, and
  suspicion votes.
- a partial unique index preventing two live rows for one stable `NodeId`.

The deployment script `database/postgresql/membership.sql` installs into
an empty Membership namespace, upgrades schema 1 or checks schema 2 in one
transaction under a PostgreSQL advisory lock. After extracting the SQL
from `Lakona.Game.Clustering.Postgres`, deployment automation can run this
command.

```bash
psql "$LAKONA_DEPLOYMENT_CONNECTION" \
  --set ON_ERROR_STOP=1 \
  --file database/postgresql/membership.sql
```

Keep `LAKONA_DEPLOYMENT_CONNECTION` out of the game-server process and
container. Use a separate low-privilege runtime role. Adjust this example
for the deployment's schema and role names.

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

### MySQL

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

Apply `database/mysql/membership.sql` with a deployment account allowed
to create temporary tables and alter the cluster table comment. Use a dedicated connection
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

### Redis

`Redis` is supplied by the optional `Lakona.Game.Clustering.Redis` package. It
stores the complete Membership Table in one Redis hash and executes every CAS
transition atomically with Lua. A new key starts at schema 2 automatically.
The configured key must contain a Redis Cluster hash tag, such as the
default `lakona:{membership}:table`, so every field remains in one slot.

Membership is control-plane data. A production Redis
deployment must use persistence and high availability appropriate to the
environment, must not evict the Membership key, and must restrict access to
that key. Lakona sets no TTL. Deleting or evicting the key while
nodes are running creates a different cluster incarnation and fences the old
nodes. Use a separate Redis deployment or an operationally isolated keyspace
when application cache policy can evict data.

The Redis Membership Table owns its lazily created connection from the start
of the connection attempt. Canceling an operation ends only that caller's wait.
Other operations reuse the same pending attempt. Disposal rejects new work,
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

### Storage Isolation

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
automatic runtime fence. Operators cannot choose it as a namespace.
Numeric RPC `ServiceId` values identify method groups on the wire and have
no role in deployment isolation.

### Custom Providers

Every `IMembershipTable` implementation must apply the same
[transaction rules](#membership-transactions), including death proposals
that race with heartbeats. Direct writers must also enforce the
[capacity limit](#capacity-limits).

Custom `IMembershipTable` providers must implement these update semantics
and the durable generation check. Return `false` on ordinary CAS conflicts.
Throw `ClusterMembershipFencedException` if an otherwise eligible insert
would reuse or regress a committed generation. The method signatures are
unchanged. Upgrade the server and all writers together.

## Cluster RPC Composition

### Transport and Serialization

Node-to-node RPC uses framework-owned TCP and MemoryPack independently of
client endpoints. Membership RPC handles probes and version gossip only.
The Membership provider commits state changes. Applications use the
high-level game server and public membership identity and snapshot APIs.
Types under `Lakona.Game.Cluster.Rpc` are internal.

### Protocol Compatibility

The protocol identifier is `lakona.cluster.v9`. Peers negotiate this
identifier before decoding cluster payloads. Version 9 requires the retiring
host's cluster, node and process incarnation on directory release (method 5).
Version 8 accepts releases by activation ID alone, so peers reject it at
handshake even though the request fields have the same layout.
Earlier generations are rejected. Do not roll incompatible runtimes through
a live cluster. Stop the old cluster before deploying the new runtime
across all nodes. Use a new BuildTag and fresh Membership storage for
this boundary. Reuse an old store only after stopping all old nodes and
clearing their Membership data. See [Packaging and Deployment](deployment.md).

Lifecycle RPC method 20 carries Actor initialization arguments and confirms
readiness at the exact activation. Older nodes reject an unsupported method.
The existing Create and Destroy method identities remain unchanged.

Initialization arguments travel only in the request. The Directory never
stores them. The owner applies them only to a new activation. Since a claim
can precede `[ActorStart]` completion, `EnsureAsync` waits for readiness
at that owner. See [Initialization Arguments](actor.md#initialization-arguments)
and [Concurrent Creation and Failure Recovery](actor.md#concurrent-creation-and-failure-recovery).

### Connection Management

The outbound factory caches connections by exact node incarnation and
endpoint. A Directory handoff may need old and new incarnations at the
same time. Connecting to one cannot evict the other. A disconnect permits
a new connection attempt on demand without replaying issued requests.

Connections are shared for the same exact route or endpoint contact. A caller
that stops waiting leaves the connection attempt running for other users. A
successful attempt remains reusable even if all waiters left. A failed attempt
evicts only its own cache entry after cleanup, so the next lookup can reconnect.
This does not replay any failed application request.

Connection state is local evidence. It neither changes Membership nor
proves that a target still owns an Actor or that an RPC will succeed.
See [RPC Connection Ownership](#rpc-connection-ownership) for cleanup,
cache hits, and endpoint reuse.

## Testing a Cluster

### In-process TestCluster

`Lakona.Game.Testing` runs several real .NET hosts in one process, each
with a separate dependency-injection container. They use the normal node
lifecycle, Membership, Actor Directory, activation catalog, and cluster
RPC stack. One shared in-memory Membership Table replaces external storage.
An in-memory transport lets tests partition and heal links.

Use this setup to exercise joins, graceful and abrupt stops, restart with
a new incarnation, role-specific configuration, and convergence. See
[Multi-node integration tests](contributing/testing.md#multi-node-integration-tests).

### Simulating Network Failures

The network control supports both two-way partitions and one-way link blocks.
Use `cluster.Network.Partition(source, target)` and `Heal(source, target)` for
both directions, or `BlockOneWay(source, target)` and `HealOneWay(source, target)`
for directed faults. `BlockedLinks` exposes a stable snapshot for assertions.
One-way faults are useful for checking that request and reply paths fail
independently instead of assuming every network failure is symmetric.

### Testing Membership Convergence

To test a request arriving before its target sees a new Membership view,
pause observation on one node while the shared table and peers advance.

1. Call `cluster.MembershipViews.Pause(nodeId)`. Advance Membership and
   await `WaitUntilBehindAsync(nodeId)`.
2. Send the requests. Await `WaitForBlockedWaiterCountAsync(nodeId, minimum)`
   to prove the expected requests reached the wait for the newer view.
   Supply a cancellation token to bound a threshold that may never be met.
3. Call `Resume(nodeId)` in a `finally` block, including on test failure.

`GetBlockedWaiterCount(nodeId)` reports cumulative arrivals during the
pause. Canceled waits still count. The threshold wait requires a paused
node. Resume preserves the count for inspection and the next pause resets it.

Bound the wait with a cancellation token if the threshold might never be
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
nodes with live Actors drain before nodes that only provide cluster services.
The remaining nodes converge between stops so Directory ownership stays
available until the last activation has released its route. Cleanup continues
across node or hosted-service failures and reports all collected errors.

### Testing Hotfix Applications

An application test can call `UseHotfixAssembly` for each node that hosts game
logic. TestCluster then scans the same generated Hotfix registrations used by a
real server, advertises only the Actors allowed by that node's roles, and lets
the test call them through `ActorAccess`. This exercises placement, Directory
lookup, remote RPC, mailbox dispatch, and activation uniqueness together.

`cluster.Node(id).Services` is the stable root provider. Resolve Hotfix-owned
services from the active generation under a lease.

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
hooks run only on the already loaded types. Use
[full host tests](contributing/testing.md#full-application-host-tests)
to exercise reload publication and rollback.

### Test Boundaries

In-process tests cannot verify provider transactions, real network
stacks, TLS, separate process death, or deployment configuration.
Exercise those boundaries with the corresponding real dependencies.

External product dependencies remain application concerns. A test fixture may
start PostgreSQL, MySQL, Redis, or another disposable resource and inject its
connection string into selected nodes with `ConfigureNodes`. Keeping that
lifecycle outside TestCluster prevents the cluster API from accumulating a
special adapter for every database and lets one expensive dependency be shared
across many short-lived cluster tests.

## Runtime Internals

### Membership Transactions

Structural updates preserve the stored `IAmAliveTime`. Only the heartbeat
operation advances it after insertion. `TryUpdateAsync` additionally compares
the proposal's `IAmAliveTime` with the stored value when transitioning to `Dead`,
in the same atomic commit as the row and view version checks. A heartbeat that
wins this race rejects the stale death proposal without changing either version.
The caller rereads the row. Startup rechecks heartbeat expiry. Suspicion
still depends on probe votes, independently of heartbeat freshness.
Generation-based replacement remains a separate operation and preserves the old
incarnation's heartbeat while fencing it.

Each structural change advances the global version. A structural change must reserve the next view version before
publishing a row. Exhaustion rejects the change without modifying that row.

Heartbeats advance only at the provider's stored UTC precision. PostgreSQL stores
microseconds (10 .NET ticks). In-memory, MySQL and Redis store individual ticks.
An unchanged or older timestamp therefore returns false, including an advance
lost during precision conversion. False can also indicate a missing or dead
incarnation. Read the current row before making ownership decisions. Across
providers use microsecond-aligned times and compare against the returned
heartbeat for structural updates.

A descriptor write is confirmed only when readback finds the same cluster,
node incarnation, and generation, the expected status, and at least the
committed row version. Other changes and newer descriptors from that
incarnation can advance the view. Shutdown confirms `Stopping` and `Dead`
separately. An observer revalidates its own identity in the view used to
vote or mark a stale peer dead, including after a write conflict.

One deterministically selected Active node per committed view removes
old `Dead` rows in bounded batches after the diagnostic retention period.
Cleanup leaves the view unchanged because these rows have already left
routing snapshots.

### Background Workers and Safety Deadlines

The Membership service runs two independent serial loops.

- The **table loop** refreshes snapshots, updates the heartbeat, and
  cleans up defunct entries.
- The **peer loop** owns failure evidence, gossip, probes, and suspicion
  votes. Initial gossip runs after activation. It cannot delay the start
  of table maintenance or replace the startup connectivity check.

Peer rounds never overlap or queue missed ticks. Each round waits
`ProbeIntervalSeconds` after the previous round finishes. Slow probes or
gossip can delay detection without blocking table contact. A gossip RPC
timeout, including transport cancellation at its own deadline, is a
best-effort delivery failure. Only lifecycle cancellation ends the loop
normally. Concurrent table snapshots advance monotonically, and suspicion
commits retain their conditional checks.

The independent safety deadline starts on table activation before startup
gossip. Elapsed time is monotonic. Persisted timestamps use UTC. A timer
closes admission before requesting shutdown and canceling Membership
operations. The gate checks expiry on admission too, in case the timer is
delayed. Startup gossip, descriptor refresh, and other operations share
the remaining renewable table-contact budget. Neither a pending request
nor a provider that ignores cancellation can hold the gate open. Shutdown
disposes the timer.

Both loops share host and safety cancellation. Unexpected termination of
either fences admission, requests shutdown, and cancels its sibling.
The service observes both tasks through completion. Entering `Stopping`
cancels peer work while table maintenance continues during Actor cleanup.
Late peer results cannot start another probe, gossip, or suspicion operation.

Final Membership shutdown cancels and joins both loops before publishing
`Dead`. A queued background task canceled before it starts has no workers
to join, so graceful shutdown can still publish `Dead`. Failures from
started workers and cancellation of the caller's stop deadline remain
observable. If the budget expires before the workers finish, shutdown
reports cancellation and does not publish `Dead` as if cleanup had finished.

### Directory Transfer and Recovery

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
silently omit a claim. Retention is bounded. An evicted or view-mismatched
session is reported unavailable and the receiver restarts the whole read.

Each partition owns one transition worker and at most one pending target view.
A newer view replaces the pending target and cancels an obsolete in-flight
transition. The worker waits for that transition to exit before starting the
latest target. Superseded results cannot modify the current view. Pending views
do not accumulate task chains or range locks, including when ring ownership is
unchanged. A superseded or failed transition makes the latest target recover
its entire owned range from surviving activation catalogs. Necessary handoff
snapshots remain subject to the existing acknowledgement and retention rules.

The receiver acknowledges the snapshot. The source directory can stop while its RPC
connection is still open. It interrupts pending view and snapshot waits and
replies `Available=false` to reads or `Applied=false` to acknowledgements.
Caller cancellation still propagates. A missed acknowledgement cannot undo
an already committed transfer. It can only delay pruning the source snapshot.

An incomplete range is never advertised as a valid empty snapshot. Ranges
moving away after a failed or superseded transition are reported unavailable
so their new owners also recover from activation catalogs. This prevents rapid
Membership changes from turning an interrupted handoff into apparently
successful empty handoffs.

Directory shutdown rejects new view installation, cancels transition work and
waits for every partition worker before reporting completion. An expired host
shutdown deadline reports cancellation. It does not report unfinished work as a
successful stop. Cancellation alone does not release a range as usable.

### Affinity Shard Recovery

Startup affinity uses a separate layout from the Actor Directory ring.
The affinity ID includes the Actor name, a policy identifier derived from
the Actor and key types, and a digest of the JSON-serialized key. It maps
to one of 1,024 shards. Each holds at most 4,096 records. A deterministic
score over the shard and each Active `NodeId` selects the shard owner.
Requests identify that authority by exact `NodeReference` and Membership
view. A participant rejects an incorrect authority or a view it has yet
to observe.

The owner can advance through consecutive views while retaining authority.
A new owner or a skipped view requires recovery of the whole shard before
serving it. Recovery is serialized per shard.

1. Collect handoff snapshots from other Active members and fenced replica
   catalog snapshots from all Active members. An old owner seals the shard
   against further writes. Retries for the same new owner can reuse its
   sealed snapshot.
2. For each key keep the highest affinity generation. At the same generation
   a confirmed record supersedes a pending record for the same target.
   Different targets at that generation are a conflict. Recovery cannot
   publish an ambiguous or over-capacity shard.
3. Recheck the owner and view before activating the recovered shard. An
   owner change or a view advance of more than one invalidates that read.
   A stale authority cannot retain a binding in a newer replica catalog.

The distinction matters when the shard owner disappears mid-bind. If
the replica retained the binding but its reply was lost, recovery can
restore that exact binding from the replica catalog. If the old owner is
gone and no surviving record proves even a reservation, a new request can
select a target. A surviving pending record still requires confirmation
from its exact target while that target remains a member.

The [affinity tests](../tests/Lakona.Game.Server.Tests/Actors/StartupActorInvokerTests.Affinity.cs)
cover lost replies, concurrent binding, delayed retention, capability
withdrawal, and stale descriptors.

### RPC Connection Ownership

The outbound channel owns a connection during negotiation. The factory owns
the negotiated transport until the RPC client constructor returns. From then
on only the runtime disposes the transport, even if startup fails. Connection
failure retains its original exception. A concurrent cleanup error is attached
as `Lakona.ClusterConnectionCleanupFailure` when the exception allows it.

The outbound client factory observes RPC connection state changes and evicts
`Stopped` or `Disposed` runtimes from its connection cache. Because state
notifications are asynchronous, it also checks the runtime state before
returning a cached client. Subsequent callers share one new connection attempt
on demand. The factory never replays issued requests. A stopped runtime keeps
draining responses already received, and transport cleanup follows
`Disconnected`. The factory retains ownership of evicted clients until cleanup
finishes so shutdown also cancels and joins clients still draining.

Warm cache hits reuse their existing entry without constructing a candidate,
connection delegate, or lazy connection task. Entry creation happens only on a
miss under the factory lifecycle lock. Concurrent callers for the same key share
one connection attempt. Canceling a caller only cancels its wait, while factory
shutdown cancels and joins the owned attempt. Both exact-route and formation
contact lookups retain the same state checks and ownership rules.

A late request using an old incarnation can reconnect to a reused endpoint and
leave an additional live connection under the old cache key. That connection
is retained until its actual disconnect or factory shutdown. Idle time alone
does not trigger eviction. Fixed-endpoint TCP restart coverage verifies
that current-incarnation, endpoint-contact, and late previous-incarnation
connections are reused within each generation, reclaimed after each peer
restart, and all closed at final factory shutdown.

Shutdown closes admission before invoking any callbacks. All synchronous
and asynchronous disposers share one completion and its final outcome.
Cancellation and disposal begin for all owned clients before shutdown waits.
Failures from cancellation, connected clients and final disposal are reported
after cleanup, in that order. A failed connection attempt reports its own
startup and cleanup errors to its waiters.

### Performance Boundaries

- Table refreshes and probes run periodically. `MonitoredNodes` and
  `IndirectProbes` bound the steady-state fan-out. Keep probing bounded
  for tens or hundreds of nodes. All-to-all probing increases load, and
  aggressive intervals can create false suspicion during pauses or overload.
- Descriptor and membership mutations may retry under CAS contention.
  Loss of the shared store prevents joins, replacements, and evictions
  from committing. Plan production backups, connection limits, and
  monitoring for the chosen provider.
- An incomplete Directory transition blocks the affected range. An ensure
  may need an extra round trip to confirm readiness even after placement.

Typed Hotfix Actor calls retain requests until a cached MemoryPack codec writes
into the final RPC envelope. Received payloads use owned frame slices and replies
use direct writers, without Type-based serializer reflection, intermediate array
copies or `ClusterMessage` payload wrapping. Allocation changes to this path need
a focused benchmark and architecture assessment. Shared buffer ownership follows
[RPC frame ownership](rpc/architecture.md#frame-ownership).

## Related Documents

- [Actors and Hotfix Behavior](actor.md) covers the programming model
  and the caller's guarantees.
- [Configuration](configuration.md#cluster) defines endpoints, Membership
  options, provider registration, and defaults.
- [Packaging and Deployment](deployment.md) defines BuildTag compatibility
  and the upgrade process.
- [Sessions](session.md) defines recovery and delivery guarantees.
- [Observability](observability.md) covers cluster telemetry and diagnosis.
- [Runtime Performance](performance.md) describes benchmarks and regression
  checks.
