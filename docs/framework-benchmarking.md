# Cross-Framework Game Server Benchmarking

How do throughput and latency change when the server handling a request
can answer it locally, has to call a known worker, or must first find the
Actor that owns the state?
The [framework benchmark](../benchmarks/framework/README.md) runs all
three paths on Lakona and [Pinus](https://github.com/node-pinus/pinus).
It measures the whole round trip from a separate client process.

The **`local-dev` profile** runs both native stacks on one
workstation. Use it to investigate throughput and tail latency as payload
size and concurrency change. The client and servers compete for CPU, memory,
scheduler time, and loopback resources. Keep these results local to
development. The [publishable profile](#publishable-profile) specifies the
additional evidence needed for a public comparison and is not implemented.

To isolate a change to one Lakona path, use the focused probes in
[Runtime Performance](performance.md#focused-measurements).

## Local Version 1

Run the default comparison from the repository root. The
[local benchmark guide](../benchmarks/framework/README.md) lists the
prerequisites, command options, output layout, interruption behavior, and
validation commands.

```powershell
pwsh -NoProfile -File benchmarks/framework/run.ps1
```

One command checks prerequisites, prepares the selected adapters, allocates
ports, starts the processes, waits for readiness, runs the native drivers,
validates results, shuts down the deployment, and writes a console summary
and a self-contained Markdown report. A clean checkout with the prerequisites
must produce a useful report without manual process coordination. Failures
should identify the missing prerequisite, failed process, or invalid response.

### Choose a Suite

Both suites cover two frameworks and three workloads. Each outstanding
slot has one persistent connection. The drivers issue a new call when the
previous call in that slot finishes.

| Suite | Payload bytes | Outstanding calls | Warm-up | Measurement | Cases before filters |
| --- | --- | --- | --- | --- | ---: |
| [Default smoke](../benchmarks/framework/suites/smoke.json) | 32 | 16 | 2 s | 5 s | 6 |
| [Full version 1](../benchmarks/framework/suites/v1.json) (`-Suite v1`) | 32, 256 | 1, 16, 64, 256 | 5 s | 15 s | 48 |

Declare a safe concurrency ceiling for the environment and disclose any
subset you run. Fixed concurrency measures achieved throughput
under that load. The highest observed point cannot establish a universal
capacity limit. Keep the load visible when comparing tail latency.

### What Each Request Does

| Workload | Common behavior | [Lakona adapter](../benchmarks/framework/adapters/lakona/README.md) | [Pinus adapter](../benchmarks/framework/adapters/pinus/README.md) |
| --- | --- | --- | --- |
| `frontdoor.echo` | Return the payload unchanged at the entry node. | Generated Game client over WebSocket with MemoryPack. | WebSocket connector handler with JSON encoding. |
| `cluster.direct` | The entry node calls a known worker and relays its response. | A generated TCP client calls the Game service on `worker-1`. | The connector calls `toServer` for `worker-server-1`. |
| `cluster.routed` | Resolve a logical key, call its owner, and relay the response. | `ActorAccess` and the distributed Actor Directory route over TCP/MemoryPack. | A registered worker route selects a backend for the native remote proxy. |

The drivers check the request ID, payload, and actual responding node.
For routed calls, both adapters derive one of 256 keys from the request ID
and use the same FNV-1a rule to determine the expected worker. Checking the
terminal node catches a local echo or a call to the wrong worker even if
the returned bytes look right.

Lakona starts three Game hosts with App/Hotfix binding and an isolated
Redis Membership container per case. It places the 256 Actors before
readiness and completes Game handshakes before warm-up. Pinus runs a
connector and two workers. Its master manages the deployment outside the
request path. These measurements cover steady-state routing. Actor
placement, client setup, and process startup have separate costs.

### Compare Cluster Paths with Echo

Measure the external round trip from the driver through Node A to Node B
and back through Node A. This is the primary comparable result. An optional
histogram recorded inside Node A can diagnose the A–B–A leg, but each
framework must instrument it within its own runtime.

Include an echo case with the same framework, payload, concurrency, and
mode in every cluster comparison. The report shows absolute measurements
and ratios of requests per second (RPS) and p50 to the matching echo values.
For example, `0.80x` in `RPS / echo` means the path handled 80% as many
requests per second as echo. A workload filter can omit the baseline.
A dash indicates that the corresponding baseline value is absent or zero.

Check that both cases are valid before interpreting a ratio. Queueing and
saturation affect the paths differently, so subtracting their latencies
cannot isolate RPC cost. A raw transport echo can help establish the network
floor and driver capacity. It does not measure the framework.

## Reading the Results

The console prints the run ID, number of valid cases, and output directory.
Use the run's `report.md` for the comparison and `summary.json` for case
details, configuration, and environment. Repeating the same selection
preserves suite and case identities and creates a new run ID.

### Completion and Validity

Check `run-manifest.json` for execution status and `validation.json` for
per-case validity. A run can finish writing its report with invalid cases.

| Coordinator exit | Meaning | Where to look |
| --- | --- | --- |
| `0` | All selected cases passed validation. | Compare the valid rows in `report.md`. |
| `1` | The run completed with at least one invalid case. | Inspect `validation.json` and the corresponding `work/<case>/case-result.json`. |
| `2` | The coordinator encountered an error. | Check the console, the manifest if created, and `logs/`. |
| `130` | The coordinator handled cancellation. | Check the incomplete run and cleanup logs. |

If startup, execution, or cleanup fails after the run directory is created,
the coordinator records an incomplete run and the error. Keep the failure
evidence even when no final summary is available.

### Accounting and Latency

The [case validator](../benchmarks/framework/src/FrameworkBenchmark.Coordinator/CaseResultValidator.cs)
checks the schema, case, framework, and workload identities, requires
adapter metadata, and requires non-negative counts and finite, non-negative
throughput. Each started request needs exactly one terminal outcome.

```text
started   = completed + timedOut + disconnected + canceledAtDrain
completed = succeeded + rejected + corrupt + misrouted
histogram.totalCount = completed
```

`duplicateResponses` is a separate error count. Rejections, corruption,
misrouting, timeouts, disconnects, drain cancellations, and duplicates
must all be zero. Never report an invalid case as successful throughput.

- **Achieved RPS** divides successful requests by the configured measurement
  duration in seconds. A request issued during measurement can still
  succeed while outstanding calls drain.
- **Latency** includes every completed response, even a rejected or
  misrouted response in an invalid case. Compare this with
  [LoadTesting summaries](performance.md#loadtesting-latency-summaries),
  which take samples from successful operations only.
- **Distribution** uses the suite's histogram configuration. Bucket bounds
  increase, counts are non-negative and sum to the total, and the maximum
  must stay within range. The report shows p50, p95, and p99 as nearest-rank
  bucket upper bounds in microseconds, plus the recorded maximum.

For diagnosis retain the mergeable distributions in `histograms/`, the
per-case command and result in `work/`, and the process logs. Read the
framework revision, runtime, build mode, transport, serializer, routing,
and local environment alongside the timing results. Native measurements
include each stack's protocol and serialization costs. Do not combine
different workloads into a single framework score.

## Framework and Adapter Boundaries

The platform has five independently replaceable parts behind one command.
The neutral coordinator, protocols, result schema, and common load policy
must remain independent of Lakona runtime assemblies. Only a Lakona adapter
may use `Lakona.Game.LoadTesting` for framework-specific work.

| Part | Responsibility |
| --- | --- |
| [Specification](../benchmarks/framework/schemas/) | Define versioned workloads, topologies, parameters, correctness rules, and any shared data-plane protocol in language-neutral terms. |
| [Coordinator](../benchmarks/framework/src/FrameworkBenchmark.Coordinator/BenchmarkCoordinator.cs) | Locate or build pinned revisions, start the declared processes, wait for readiness, apply the suite policy, stop the deployment, and assemble the result bundle. |
| Load generator | Apply the shared case command and load policy. Timestamp requests in the driver and retain a mergeable histogram or equivalent distribution. |
| Framework adapter | Implement the smallest native application and deployment for the workload, plus the driver that speaks the framework's ordinary client protocol. |
| [Reporter](../benchmarks/framework/src/FrameworkBenchmark.Coordinator/BenchmarkReportWriter.cs) | Read the common result schema and present each workload separately. Keep framework-specific diagnostics with the evidence. |

### Adapter Contract

Define a workload by its observable behavior, payload, topology, and
correctness rules. Adapters use normal dispatch and production-facing
configuration available to users. For example, `cluster.routed` requires
finding the correct owner. Pinus can use its native routing mechanisms
without implementing an Actor layer. An adapter that cannot provide the
semantics must report the workload as unsupported. Substituting
`cluster.direct` would omit the lookup.

Declare framework name, exact revision, runtime, build mode, license
source, supported workloads, and material configuration. The
[adapter manifest](../benchmarks/framework/schemas/adapter-manifest.schema.json)
describes commands, ports, and server roles. Document readiness, supported
modes and topologies, serializer, transport, routing, timeouts, and any
diagnostics that preserve the measured behavior. Report differences in
Actor models, schedulers, memory management, serialization, and routing.

Lakona and Pinus differ in language, runtime, dispatch, and cluster model.
These differences exercise the shared contract. Pinus comes from the
Pomelo lineage. A direct Pomelo adapter is unsupported and would require
a separately justified version and protocol contract. Naming a candidate
does not imply support, endorsement, or redistribution rights. Pin an
exact upstream revision for each run and respect its license.

### Lifecycle and Timing

Keep control operations outside the measured path. The coordinator uses
the manifest and out-of-band process contracts. These must cover preparation,
startup, readiness, reset to a known seed, diagnostic snapshots, and shutdown.
A native driver runs as a separate child process. Per-request communication
with the coordinator would add an extra hop and distort the comparison.

The [suite timing fields](../benchmarks/framework/schemas/suite.schema.json)
are enforced budgets. Warm-up follows the suite's versioned policy.
Do not pick a favorable interval after observing the run.

| Phase | Rule |
| --- | --- |
| Preparation | Prepare each selected adapter separately from server startup. |
| Startup | `startupTimeoutMilliseconds` bounds the entire group from first start through final readiness. Each server also has a `readinessTimeoutMilliseconds` limit. |
| Measurement | After `warmupMilliseconds`, issue calls for `measurementMilliseconds`. Each call has its own `requestTimeoutMilliseconds`. |
| Drain | Stop issuing calls. Outstanding requests have until the earlier of their own deadline and the shared `drainTimeoutMilliseconds` deadline. |
| Shutdown | `shutdownTimeoutMilliseconds` limits each server's optional `shutdown` command, even after startup failure or cancellation. |

A response during drain can complete normally. Expiry at the common
deadline counts as `canceledAtDrain` and expiry at the request deadline
counts as `timedOut`. If both deadlines coincide, the drivers classify the
cancellation as `canceledAtDrain`. Release clients after outstanding calls
settle. A late response cannot turn a terminal failure into a success.

### Cleanup and Interruption

The coordinator attempts every server in reverse startup order. A manifest
can supply a `shutdown` command for resources outside the process tree,
such as the Lakona adapter's Redis container. The command runs before
stopping the server process tree, including after readiness failure or
cancellation. A timeout fails the run and cleanup continues.

Each owned command or server process has a separate five-second grace
period for forced termination and output draining. Output reads are
cancellable. Report cleanup failures alongside the original failure and
never claim successful resource release if forced cleanup fails.
Abrupt termination of the coordinator itself falls outside this guarantee.

## Publishable Profile

The rest of this document defines requirements for a future public
comparison. These requirements extend the same specification, lifecycle,
adapter, and result boundaries. The local tool requires neither automated
LAN orchestration nor a separately deployed benchmark platform.

### Measurement Modes

**Native mode** keeps each framework's recommended transport, serialization,
generated bindings, and routing. Disclose all material protocol and
configuration choices. The [version 1 run manifest](../benchmarks/framework/schemas/run-manifest.schema.json)
identifies `profile` as `local-dev` and `mode` as `native`. The current suite
does not expose a mode selector. Keep mode explicit in run identity and
results as configuration evolves.

**Controlled mode** holds the wire format and serialization constant to
study networking, scheduling, dispatch, and RPC costs. Use one standalone
generator independent of the frameworks under test. Freeze a versioned
binary frame layout, byte order, size limits, checksum algorithm, and
common success and error representation before implementing adapters.
Keep JSON off this measured data path.

Requests must identify the request, operation, target Entity where
applicable, and payload. Responses correlate to the request and return
the specified payload, checksum, state version, or error. Use identical
payload bytes and operation semantics across frameworks, and route
the controlled frames through each framework's normal dispatch.

Keep native and controlled results in separate tables. Never rank the
two modes together.

### Standard Workloads

A published comparison needs a stateless front-door path, a direct cluster
call, and a routed or stateful workload at minimum. Each workload has a
deterministic response the driver can validate. The full catalog adds three
workloads to the [local cases](#what-each-request-does).

| Workload | Required semantics | Primary cost represented |
| --- | --- | --- |
| `frontdoor.echo` | Return the request payload unchanged | Complete unary request/response path |
| `frontdoor.checksum` | Return a specified checksum of the payload | Dispatch plus small deterministic work |
| `state.serial-increment` | Route by Entity ID, increment its state once, and return the new version | Mailbox or equivalent state serialization |
| `cluster.direct` | Node A calls a known service on Node B and returns its response | Direct inter-node RPC |
| `cluster.routed` | Node A resolves an Entity or Actor location, calls its owner, and returns its response | Lookup, routing, and inter-node RPC |
| `gateway.forward` | A gateway forwards the client request to a logic node and relays the response | Typical client-to-cluster path |

Version the exact matrix with the suite. Clearly identify any subset and
preserve its workload definitions. The full parameter families include
payloads of 32 bytes, 256 bytes, 4 KiB, and 64 KiB and fixed concurrency
of 1, 16, 64, 256, and 1,024 within the environment's declared safe ceiling.
Vary Entity IDs and connections to distinguish a single hot destination
from distributed traffic. The larger payloads, higher concurrency,
open-loop rates, and tests that vary target distribution extend beyond
`local-dev`.

### Standard Topologies

| Topology | Process placement | Question answered |
| --- | --- | --- |
| `local-dev` | Load generator and all required server processes on one workstation | Local development comparison only |
| `single-node` | Load generator and one server on separate hosts | Front-door framework capacity |
| `same-host-cluster` | Two server processes on one host | Process and framework RPC overhead with minimal network variance |
| `lan-direct` | Load generator, Node A, and Node B on separate LAN hosts | Direct inter-node RPC under a real network hop |
| `lan-routed` | Separate load generator, gateway/source, directory if required, and target node | Routed or forwarded cluster behavior |

Only `local-dev` is implemented. Label same-host and loopback results
explicitly. A network-cluster claim requires a real network hop. Separate
virtualized, containerized, and bare-metal environments. Containers can
pin build inputs. Record host networking, CPU placement, and container
limits as well.

### Load Policy

Use both capacity and latency runs.

- **Capacity.** With fixed outstanding concurrency, plot throughput,
  errors, and latency growth as the system approaches saturation.
- **Latency.** With open-loop arrivals, offer fixed rates below, near, and
  above the knee of the throughput curve. Include rates common to all
  frameworks and rates based on each framework's measured capacity.

Common rates alone can compare one framework at idle with another beyond
saturation. Percentages of each framework's capacity alone hide absolute
capacity differences. Report both views. Correct for coordinated omission
so pauses appear as delayed or timed-out requests even when the system
falls behind the offered rate.

### Required Results

Keep the [local results](#accounting-and-latency), correctness accounting,
and absolute and relative cluster curves. Add the following measurements.

- Offered and achieved requests per second
- p50, p95, p99, p99.9, and maximum observed latency
- Server CPU time, CPU utilization, physical cores, and throughput per physical core
- Process resident or working-set memory
- Network bytes and packets sent and received
- Framework revision, runtime, transport, serializer, build mode, effective
  configuration, and environment identity

Collect resources outside measured processes where the OS allows it.
Extra instrumentation in one adapter must not materially alter its work.
Allocation rate, GC pauses, allocator statistics, scheduler queues, and
traces help explain a result. Keep them in framework-specific sections.
Use a shared bytes-per-operation ranking only if runtimes and measurement
semantics are equivalent.

### Reproducibility and Fairness

1. Pin framework commits or immutable releases. Preserve the complete
   adapter source and effective configuration. Use production or release
   builds with debuggers and verbose logging disabled.
2. Reserve the machines. Avoid unrelated work and record CPU model,
   physical and logical cores, memory, OS, runtime, power policy, CPU
   affinity, and network interfaces.
3. Place generators away from the measured servers. Use a control run to
   show that neither the generator nor the network limits the result.
4. Run independent processes for each repetition. Rotate or randomize
   framework order to reduce thermal and temporal bias. The default summary
   requires at least five valid independent runs and reports variation
   alongside the central result. Keep failed correctness checks visible
   even when another repetition is faster.
5. Retain raw samples, histograms, counters, validation results, and
   process logs. Each execution must produce an immutable bundle with at
   least the following contents.

```text
run-manifest.json       Suite, framework revisions, configuration, environment
summary.json            Common calculated metrics and validity
histograms/             Mergeable latency distributions
counters/               Time-series process and network observations
validation.json         Response and error accounting
logs/                   Coordinator and framework process logs
report.md               Human-readable comparison for this bundle
```

Record both schema and calculation versions so a recalculation from old
raw data remains identifiable. Store canonical throughput baselines in
retained run artifacts or a trend store. Keep hardware-specific pass/fail
thresholds out of source control.
