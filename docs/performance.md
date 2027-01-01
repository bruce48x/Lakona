# Runtime Performance

Use this register to investigate the cost of one Lakona runtime path or
interpret a load-test result. Start with the question you need to answer.

| Question | Where to look |
| --- | --- |
| What tradeoffs do the current KCP defaults make? | [Accepted KCP risks](#accepted-kcp-risks) |
| Which operations contribute to p99, and what happens on cancellation? | [LoadTesting latency summaries](#loadtesting-latency-summaries) |
| Which benchmark isolates a particular runtime cost? | [Focused measurements](#focused-measurements) |
| What does a complete request or cluster call cost across frameworks? | [Cross-framework benchmarking](framework-benchmarking.md) |

Focused tests and probes can reproduce a regression in a shared runtime path.
The cross-framework benchmark compares complete deployments on one workstation.
Its multi-machine profile is a design for future work.

## Investigation Workflow

1. Isolate one risk. Identify or add a deterministic regression test or
   benchmark that exercises the real shared path and can expose the symptom.
2. Record the baseline. For quantitative claims, include runtime, OS, CPU
   count, GC mode, workload size, concurrency, and warm-up policy.
3. Measure the relevant signals. These normally include throughput,
   p50/p95/p99 latency, allocation, CPU time, and a path-specific signal
   for contention or delayed work.
4. Verify one fix in isolation. Preserve cross-index atomicity, ordering,
   lifecycle, cancellation, unload, and protocol guarantees. A collection
   change alone provides no evidence that these guarantees survived.
5. Move lasting behavior and lifecycle rules into the owning guide and
   remove completed entries from this register.

| Risk status | Evidence |
| --- | --- |
| Candidate | Static evidence suggests a cost. No repeatable measurement has confirmed it. |
| Measured | A repeatable benchmark demonstrates material impact. |
| Fixing | An isolated implementation and regression benchmark are active. |
| Accepted | The measured cost has a documented bound or deployment constraint. |

## Accepted KCP Risks

The [KCP transport contract](rpc/transport-contract.md#kcp) defines the
send and receive bounds. Both decisions below retain those bounds.

### Idle Scheduling and Active Latency

A 20 ms update interval and a 128-segment send window improved small-message
latency and throughput and shortened large transfers in the measured cases.
The cost appeared in idle scheduling. A separate single-process probe with
200 idle connection pairs measured the following allocations over five seconds.

| Configuration | Idle allocation |
| --- | ---: |
| Previous defaults, 100 ms and 32 segments | About 1.7 MiB |
| Current defaults, 20 ms and 128 segments | About 4.3 MiB |
| 10 ms candidate | About 5.2 MiB |

CPU-time samples were too coarse to establish whether CPU cost changed.
Validate deployments with many idle connections under their own workload.
Applications can select a longer `UpdateIntervalMilliseconds`. Preserve
[per-connection scheduling isolation](rpc/transport-contract.md#update-scheduling-and-failure-isolation)
when reducing idle cost.

### Large-Frame Receive Memory

The receiver grows contiguous storage incrementally. Growth and business
deserialization still allocate in proportion to payload size. The sampled
increase in peak managed memory was about 32 MiB for a 12 MiB payload and
74 MiB for a 24 MiB payload. These figures exclude the preallocated business
payload and include garbage awaiting collection. They cannot establish a
retained-buffer or process RSS bound.

Completed large accumulators transfer their storage, so the connection
releases its reference to the jumbo array. In a separate three-upload probe,
receiver allocation fell from about 107 to 97 MiB and post-GC managed memory
from about 61 to 13 MiB with the connection still open. Larger growth steps
reserve more spare capacity for a partial frame within the same frame limit.
Avoid allocating the full size from an untrusted length prefix or adding
unbounded queues of decoded frames.

### Measurement Conditions

The [RPC reliability probe](../benchmarks/rpc-reliability/README.md) compares
a pinned baseline with a working-tree snapshot over real KCP and TCP RPC
connections. It records small-message throughput and latency distributions,
large-message completion time, and per-process memory, allocation, and CPU
counters. The run artifacts capture environment, workload, and variation
across independent runs.

The KCP tuning comparison used a baseline that already included
RELIABILITY-022 and the signal and client-dispatch fixes. The recorded
artifact directory, `artifacts/rpc-reliability/kcp-tuning`, is local to the
measurement environment. The files include immutable
source snapshots from before and after tuning, hashes, build logs, replay
drivers, raw results, `summary.json`, and `report.html`.

- **Environment.** Windows, .NET 10.0.11, 16 logical CPUs, Release build,
  workstation GC, MemoryPack, separate processes, and IPv4 loopback on a
  shared workstation.
- **Small messages.** Three seconds of warm-up and 15 seconds of measurement
  per repetition, with three repetitions. The initial candidate alternated
  with the baseline. The final growth refinement used that preserved baseline.
- **Large messages.** Three repetitions per direction for 12 MiB and one
  per direction for 24 MiB.

These closed-loop local results do not establish network capacity.

## LoadTesting Latency Summaries

`Lakona.Game.LoadTesting` includes every successful operation from ramp-up
through the end of the run. Failures and cancellations have separate counts
and contribute no latency samples. For example, if 95 of 100 calls succeed
and five fail, p99 describes the slowest of the 95 successes. An operation
with no successes has no latency row. Read the counts alongside percentiles.

### Precision and Memory

- **Percentiles.** P50/P95/P99 use the nearest rank in a fixed histogram
  per operation name. Durations below 64 ticks are exact. Larger values
  use 32 buckets per power of two. The inclusive upper bound never
  understates the ranked duration and overstates a positive duration by
  less than 3.125%. Zero and `TimeSpan.MaxValue` are supported. The recorder
  rejects negative durations before recording a success.
- **Average.** A two-word sum preserves the original ticks even when
  multiple large durations would overflow a single word. The average
  rounds down to a tick.
- **Storage.** Each name has 1,888 64-bit bucket counters, or 15,104 bytes
  of counter storage regardless of request count or duration. Use stable
  operation names. A distinct name per request creates a new histogram each time.
- **Concurrency.** Recording is thread-safe. Recording successes allocates
  nothing after the operation name is initialized. Summary creation allocates
  a fixed-size histogram snapshot per name. Wait for all writers to finish
  as `LoadRunner` does. A live snapshot has no atomicity guarantee.

The [recorder](../src/Lakona.Game.LoadTesting/Internal/LoadRunRecorder.cs)
tracks up to 64 distinct error messages for each operation and exception
type and reports up to five of those messages by frequency. Use the run's
failure counts for totals. Summing the displayed errors can miss failures.

The [recording benchmark](../benchmarks/load-recording/README.md) measures
recorder cost and allocations against a pinned pre-fix revision, independently
of RPC transport and application latency.

### Run Completion and Cancellation

[LoadRunner.RunAsync](../src/Lakona.Game.LoadTesting/LoadRunner.cs) checks
for cancellation before starting each virtual user, including when ramp-up
is zero. Each scenario must cooperate with cancellation and await its own
resource cleanup. The runner waits for every started user with no cleanup
timeout.

| Event | Result |
| --- | --- |
| Planned expiry after ramp-up plus duration | Stop scheduling, cancel active users, wait for cleanup, and return a summary. |
| Caller cancellation before, during, or after startup | Stop scheduling, cancel and drain any started users, then throw `OperationCanceledException` with the caller's token. |
| Scheduling failure | Cancel and drain started users before propagating the failure. |
| Individual scenario failure | Record the failure and allow other users to continue. |

Virtual user starts use absolute offsets on the same monotonic clock as the
run deadline. Slow starts consume ramp time. Overdue starts catch up while
the plan is active. The combined ramp and duration must fit a `TimeSpan`.
Longer runs use bounded timer intervals. An independent cancellation during
an active run is a failed operation. A measured exception that also exits
the scenario contributes one error, attributed to that operation.

Console load runs require at least one accepted login. Exit 2 means an
operation or user failed. Exit 3 means no login succeeded before the end
and no failure was reported. Zero input rate is valid after login.
Existing projects own their generated files. Move reply validation inside
the measured login delegate, check cancellation before dispatch and check
the login sample count after the failure check in `RunLoadAsync`. Allow
dispatched calls to finish before disposing the client.

For each operation and exception type the summary shows up to five messages
ranked within the first 64 distinct messages. `ErrorOmissions` reports both
untracked occurrences and tracked occurrences outside the displayed sample.

### Consumer Compatibility

Since LoadTesting 0.1.4, handle caller cancellation explicitly. Callers
that previously received a partial summary now receive cancellation.
Planned expiry still returns a summary.

LoadTesting 0.2.0 changed operation totals, successful, failed, and canceled
counts, latency sample counts, and error occurrence counts to `long` throughout
recording and reporting. User counts remain `int`. The constructors, properties,
and deconstruction signatures of `LoadRunSummary`, `LoadOperationLatencySummary`,
and `LoadErrorSummary` changed. Recompile consumers against 0.2.0 or later
and use `long` for variables that receive these counts. Replacing the DLL
alone breaks existing binaries. Normal text formatting and the latency
distribution algorithm are unchanged.

## Focused Measurements

### Runtime Synchronization

Keep changes to synchronization and buffer ownership scoped to one measured
path. Use the contract owner to check behavior and the measurements below
to evaluate its cost.

| Path | Contract owner | Performance evidence or reconsideration check |
| --- | --- | --- |
| Reliable Push | [Sessions](session.md#reliable-push-and-resume) | Measure contention and delivery latency before widening lock scope. |
| Actor execution | [Actor turns](actor.md#actor-turns-and-hotfix-generations) | Measure mailbox throughput and cross-Actor interference. |
| RPC admission and send lifetime | [Server admission](rpc/architecture.md#connection-and-request-admission) and [client lifetime](rpc/architecture.md#client-lifetime) | Measure overload and stalled-send behavior. |
| Client dispatch handoff | [Ordered message entry](rpc/architecture.md#ordered-message-entry) | Retain a deterministic concurrent-post regression alongside scheduling measurements. |
| KCP synchronization and scheduling | [KCP contract](rpc/transport-contract.md#kcp) | Use the [reliability probe](../benchmarks/rpc-reliability/README.md) with idle and active connections. |
| Timer scheduling | [Actor timers](actor.md#timers) | The [wakeup benchmark](../benchmarks/timer-wakeup/README.md) compares ordinary and gated registration bursts. Use [LakonaTimerPerformanceTests](../tests/Lakona.Game.Server.Tests/LakonaTimerPerformanceTests.cs) for full Hotfix dispatch. |
| Cross-node Actor encoding | [Cluster RPC](cluster.md#cluster-rpc-composition) | Measure allocations across request encoding, receive and reply paths before introducing extra copies or reflection. |
| Cross-node client-cache hits | [Cluster client ownership](cluster.md#cluster-rpc-composition) | The [cache benchmark](../benchmarks/cluster-client-cache/README.md) covers exact-route and formation-contact lookups, including concurrent hits. Its percentiles describe 1,000-lookup batch means. Measure individual calls and end-to-end RPC separately. |
| Typed RPC frame writing | [Frame ownership](rpc/architecture.md#frame-ownership) | Removing a payload allocation is structural evidence. Verify throughput gains with a benchmark. |

### RPC Route Metrics

Route classification and metric labels follow
[Observability](observability.md#rpc-requests).
The [route-metrics benchmark](../benchmarks/rpc-route-metrics/README.md) compares
recording cost and real 32-byte loopback requests against a pinned pre-fix runtime,
both with and without metric listeners. Loopback measurements include dispatch
and framing, but do not represent network latency or exporter cost.

### Session Population Collection

Collection freshness and failure semantics follow
[Observability](observability.md#session-population).

The [population benchmark](../benchmarks/session-population/README.md) compares
direct scans, forced refreshes and cache hits against a pinned baseline. It also
measures heartbeat and disconnect/rebind operations with and without concurrent
metric collection. Cache-hit measurements must not stand in for refresh cost.

### Application HTTP Body Reads

Buffering changes must preserve the raw-body lifetime and validation contract in
[Application HTTP](http.md#request-and-response-values).

The [body-reader benchmark](../benchmarks/http-body-reader/README.md) compares
the actual reader method with a pinned pre-fix revision, covering empty, small,
and larger bodies with known or unknown lengths and segmented reads. It measures
warmed allocation and buffering cost. Measure HTTP network latency and
retained process memory separately.

### Client Notification Queue

The [notification queue contract](rpc/architecture.md#client-notification-queue)
defines delivery and warning thresholds. The queue lets the client keep
receiving responses when notification handlers fall behind. Memory use can
grow with the backlog. Before proposing a fixed bound or dropping messages,
run a representative stress or soak test. Measure notification rate,
handler latency, queue growth, retained memory, request latency, and recovery
after the burst. Account for any effect on response reception and delivery.
