# RPC Route Metrics

This probe compares OPS-002 with the pre-fix `ec121102` runtime. It measures a
registered route, first as the four metric recordings (including the candidate's
descriptor lookup), then as real 32-byte request/response exchanges through
`RpcSession` and Loopback. Only the isolated Rpc.Server builds grant the
non-packable `Lakona.Benchmarks.RpcRouteMetrics` probe access to internals.

```powershell
pwsh -NoProfile -File benchmarks/rpc-route-metrics/run.ps1 -VerifyOnly
pwsh -NoProfile -File benchmarks/rpc-route-metrics/run.ps1
```

Use a checkout containing both the pre-fix commit `ec121102` and its child
`4bb0fc00`, the OPS-002 fix. The runner verifies that pair, then extracts the
RPC server, Core, analyzer, serializer and Loopback projects from each commit
into private build directories. Both variants use the SDK selected by the
snapshots' `global.json` and the same copy of this directory's `Program.cs`
and project file. The compile-time flag selects the matching telemetry API.
Changes to today's runtime are outside this historical comparison.

`-VerifyOnly` builds both variants and executes one short pair covering both
listener settings and Loopback windows. Use it to verify compatibility only.
The default command runs the full measurement below. Each invocation prints
its own directory under `artifacts/ops-002/benchmark`. Its `manifest.json`
records full commit IDs, SDK, snapshot and workload hashes, pair order and
raw-result hashes. Only a complete run with `verifyOnly` false is a measurement.
Keep the archives and workload with the manifest to reproduce that comparison.

Three process pairs alternate execution order with tiered compilation disabled.
Each process warms both paths, then runs five 500,000-operation recording rounds
and three 32,000-request Loopback rounds per configuration. Listener-on uses a
no-op `MeterListener`, not an exporter. Loopback windows of one and eight cover
sequential latency and pipelined throughput. Request framing, response validation,
dispatch and final Session drain are timed; session creation is outside the
measurement. Recording allocation is thread-local; Loopback allocation is
process-wide. Keep other build/test activity idle while measuring.

## Recorded Comparison

Historical run on Windows x64, .NET 10, Release, 2026-11-09. The current probe
returns each encoded request frame after sending. Compare allocation numbers
only within a matching workload revision. Medians across all rounds (15 recording
samples or 9 Loopback samples per cell). Loopback times are amortized per request;
the window-eight values are not individual response latency percentiles.

| Workload | Listener | Before ns/request | After ns/request | Before/after B/request |
| --- | --- | ---: | ---: | ---: |
| Four metric recordings | Off | 67.9 | 108.3 | 168 / 168 |
| Four metric recordings | On | 75.0 | 114.4 | 168 / 168 |
| Loopback, window 1 | Off | 4,589 | 4,716 | 3,166 / 3,165 |
| Loopback, window 1 | On | 4,648 | 4,753 | 3,165 / 3,165 |
| Loopback, window 8 | Off | 2,941 | 2,950 | 2,670 / 2,662 |
| Loopback, window 8 | On | 2,901 | 2,951 | 2,667 / 2,662 |

Classification adds about 39–40 ns to the isolated recording path, with no
additional allocation. Loopback medians increased 0.3–2.8%; corresponding sample
ranges overlap (for example, listener-off/window-one was 4.43–4.95 µs before and
4.44–5.30 µs after). This run shows a small cost and no large throughput regression,
not proof of zero overhead or a production latency bound. Small process-wide
allocation differences reflect scheduling and pooled-buffer reuse; they do not
establish an allocation improvement. This probe does not measure network I/O,
exporter processing, retained memory or tail latency.

Unknown-route cardinality and original-ID diagnostics are enforced by
`RpcRouteTelemetryTests`, independently of these timing measurements.
