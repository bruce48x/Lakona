# Observability

A ready node can be missing from a dashboard. A Collector can serve
metrics from a node that has stopped sending them. Use the
[readiness probe](guardrails.md#readiness-scope) to decide where to send
traffic. Use metrics, traces, and logs to understand what happened.

To monitor a generated project or a custom host, work from the process
out to the dashboard.

1. [Register the SDK](#opentelemetry-setup) once in Server.App.
2. [Identify each process](#multi-node-deployment) before combining signals.
3. [Connect the Collector and dashboards](#collector-and-dashboards).
4. [Verify the path](#verify-and-troubleshoot) with real game traffic.
5. Use the [instrumentation reference](#instrumentation-scopes) to
   interpret individual signals and build alerts.

## Ownership Boundary

Lakona produces metrics through `System.Diagnostics.Metrics.Meter`,
traces through `System.Diagnostics.ActivitySource`, and logs through
`Microsoft.Extensions.Logging.ILogger`. It propagates W3C trace context.
There is no Lakona-specific protocol or exporter.

The RPC host clears the startup activity in its own asynchronous scope.
Unrelated requests must not inherit the span that started the listener.
RPC v1 carries no dedicated trace context, so the caller's activity does
not automatically cross the connection. Local work started by a handler
can still inherit an activity created inside that handler.

The application owns the OpenTelemetry SDK, sampling, processors, exporters,
Collector topology, retention, dashboards, and alert rules. This lets the same
Lakona process work with OTLP, Prometheus, Grafana, Jaeger, Tempo, Loki,
Application Insights, or another OpenTelemetry-compatible stack without a
Lakona adapter.

## OpenTelemetry Setup

Install the packages in the stable application host so they stay active
across Hotfix reloads. From a generated project's root, run these commands.

```bash
dotnet add Server/App/Server.App.csproj package OpenTelemetry.Extensions.Hosting
dotnet add Server/App/Server.App.csproj package OpenTelemetry.Exporter.OpenTelemetryProtocol
dotnet add Server/App/Server.App.csproj package OpenTelemetry.Instrumentation.Runtime
dotnet add Server/App/Server.App.csproj package OpenTelemetry.Instrumentation.AspNetCore
```

Pin compatible versions in the application. Add the imports to
`Server/App/Program.cs`.

```csharp
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
```

Add the registrations inside the existing `LakonaGameServer.RunAsync`
callback before startup. Here `server` is the callback's
`LakonaGameServerBuilder`. Keep the transport, serializer, Membership
Adapter, and other application registrations. The [Agar host](../samples/Game.Unity.Agar/Server/App/Program.cs)
shows all three signals in a working project.

```csharp
server.AddServices(services =>
{
    services.AddOpenTelemetry()
        .WithMetrics(metrics => metrics
            .AddMeter(LakonaGameServerTelemetry.MeterNames.ToArray())
            .AddRuntimeInstrumentation()
            .AddOtlpExporter())
        .WithTracing(tracing => tracing
            .AddSource(LakonaGameServerTelemetry.ActivitySourceNames.ToArray())
            .AddAspNetCoreInstrumentation()
            .AddOtlpExporter());
});

server.ConfigureLogging(logging => logging.AddOpenTelemetry(options =>
{
    options.IncludeFormattedMessage = true;
    options.IncludeScopes = true;
    options.AddOtlpExporter();
}));
```

Set the standard `OTEL_*` environment variables in the server process.
For example, in Bash use the following settings.

```bash
export OTEL_SERVICE_NAME=game-gateway
export OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317
export OTEL_EXPORTER_OTLP_PROTOCOL=grpc
```

In PowerShell, use `$env:OTEL_SERVICE_NAME = 'game-gateway'` and set
the remaining variables the same way. The SDK's default resource reads
`OTEL_SERVICE_NAME` and `OTEL_RESOURCE_ATTRIBUTES` for all three signals.
Environment variables cannot register an SDK or subscribe to Lakona's
meters and activity sources on their own.

The [OpenTelemetry .NET exporter guide](https://opentelemetry.io/docs/languages/dotnet/exporters/)
describes exporter installation and protocol options. Runtime instrumentation
covers .NET runtime signals. Add separate host/process instrumentation for
machine and network monitoring as needed.

Replace `AddOtlpExporter` with the exporter required by the deployment. Lakona
does not need to know whether the Collector writes to Prometheus, Tempo,
Jaeger, Loki, or a hosted observability service.

## Multi-node Deployment

Use one SDK pipeline per process. Attach the service name, environment,
region, and instance ID as resource attributes. Send all processes to the
same Collector tier. Use standard runtime, process, and host instrumentation
for CPU, memory, GC, network, and other host signals.

For example, use the common OTLP endpoint above with these identities.

| Process | `OTEL_SERVICE_NAME` | `service.instance.id` |
| --- | --- | --- |
| Gateway | `game-gateway` | `gateway-1` |
| Data | `game-data` | `data-1` |
| Battle | `game-battle` | `battle-1` |

Set the resource attributes for `gateway-1` in the same environment.

```bash
export OTEL_RESOURCE_ATTRIBUTES=service.namespace=my-game,deployment.environment.name=production,service.instance.id=gateway-1
```

Use the same namespace and environment for the other nodes, replacing the
instance id. Replicas of a role share a service name but must have distinct
instance IDs. Use the pod UID or another process-instance identity when
instances can overlap. These attributes identify telemetry resources. They do not set `Lakona:Node:Id` or determine cluster admission.
See [OpenTelemetry resources](https://opentelemetry.io/docs/languages/dotnet/resources/).

The monitoring tier operates independently of Lakona Membership.

```text
Gateway / Data / Battle -- OTLP --> Collector -- metrics --> Prometheus
                                            -- traces  --> Tempo / Jaeger
                                            -- logs    --> OTLP-capable log backend
                                                           |
                                                        Grafana
```

The Collector may run on a monitoring host, as an agent on each host, or behind
a shared ingestion endpoint. A Collector outage is a telemetry delivery issue.
It does not provide evidence that Membership or readiness has failed.

## Collector and Dashboards

### Start Collection

The following Collector configuration exposes metrics for Prometheus
and prints traces and logs for verification. Use it on a private network.
Replace the debug outputs before running a production deployment.

Install an OpenTelemetry Collector distribution containing the `otlp`
receiver, `batch` processor, and `prometheus` and `debug` exporters, such as
the contrib distribution. Pin its version in deployment configuration and
validate its configuration before starting it. Save this as
`otel-collector.yaml` on the monitoring host.

```yaml
receivers:
  otlp:
    protocols:
      grpc:
        endpoint: 0.0.0.0:4317
processors:
  batch: {}
exporters:
  prometheus:
    endpoint: 0.0.0.0:9464
  debug:
    verbosity: detailed
service:
  pipelines:
    metrics:
      receivers: [otlp]
      processors: [batch]
      exporters: [prometheus]
    traces:
      receivers: [otlp]
      processors: [batch]
      exporters: [debug]
    logs:
      receivers: [otlp]
      processors: [batch]
      exporters: [debug]
```

Run the installed binary (use `otelcol-contrib.exe` on Windows).

```bash
otelcol-contrib validate --config=otel-collector.yaml
otelcol-contrib --config=otel-collector.yaml
```

Resolve `otel-collector` in the node environment to this host, or replace that
name in `OTEL_EXPORTER_OTLP_ENDPOINT` with its reachable address. For containers,
publish port 4317 to the game-node network and 9464 to the Prometheus network.
`localhost` inside a game container refers to that container.

For durable traces and logs, replace `debug` in each pipeline with the
chosen backend's OTLP exporter, endpoint, credentials, and TLS settings.
Include the exporter in the relevant pipeline as well as declaring it.
Use TLS and authentication when traffic crosses a trust boundary. Size
Collector memory, queues, retries, and storage for the expected volume.

See the [Collector configuration reference](https://opentelemetry.io/docs/collector/configuration/)
for pipeline and transport configuration.

### Connect Prometheus and Grafana

Add this scrape job to an installed Prometheus server's `prometheus.yml`, then
reload or restart Prometheus using its deployment's normal procedure.

```yaml
scrape_configs:
  - job_name: lakona-collector
    scrape_interval: 15s
    honor_labels: true
    static_configs:
      - targets: ['otel-collector:9464']
```

Replace the target with the Collector address reachable from Prometheus.
Point Prometheus at the Collector's `/metrics` endpoint.
The exporter maps service namespace/name to `job` and service instance id to
`instance`. `honor_labels` preserves these application identities. Additional
resource attributes are available through `target_info`. Avoid copying every
resource attribute onto every metric. Exported metric names can normalize dots
and append unit/type suffixes. Inspect `/metrics` before writing queries for
your pinned exporter version. See the
[Prometheus exporter reference](https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/main/exporter/prometheusexporter/README.md).

In Grafana, add a Prometheus data source pointing to the Prometheus server's
HTTP URL (normally port 9090), then use Explore to find `lakona` metrics.
With the exporter's default underscore-and-suffix translation, try these queries.

```promql
# Accepted RPC requests per second, grouped by service and process.
sum by (job, instance) (rate(lakona_rpc_server_request_started_total[5m]))

# RPC p95 duration in seconds, merging histogram buckets before computing the percentile.
histogram_quantile(0.95,
  sum by (job, le) (rate(lakona_rpc_server_request_duration_seconds_bucket[5m])))
```

Save panels with service/instance filters, then add the relevant trace and log
data sources after configuring their durable exporters. Search traces by
service and a time window containing real Actor or Membership work. Correlate
logs by trace id where the log was emitted inside an activity. Do not assume
every log has a trace id or that ASP.NET Core instrumentation covers Lakona RPC.

### Choose Panels and Alerts

A first dashboard should cover the following signals.

- host CPU, memory, network throughput, and process restarts
- `lakona.game.actor.activation.active` and mailbox queue length
- `lakona.game.session.active`, active connections, and resumable sessions
- Actor Directory unavailable/transition outcomes, Actor request proof failures,
  and notification backpressure
- RPC request rate, terminal outcome, response status, queue delay, and
  end-to-end latency
- timer capacity rejections and reliable-push continuity loss
- application HTTP request rate, error rate, and latency from ASP.NET Core instrumentation

Keep ids and unbounded business values out of metric labels. Put detailed
request context in sampled traces or structured logs instead.

Use rates/increases for counters, current values for population gauges, and
merged histogram buckets for cluster latency percentiles. Membership lifecycle
counts events. To inspect current members, query the local cluster snapshot. RPC `response`
outcomes include non-success response statuses. Chart the status attribute as
well as transport/dispatch failures.

| Alert condition | Investigate |
| --- | --- |
| A node stays unready or restarts repeatedly | Probe results, supervisor logs, Membership authority and configuration |
| Membership Table failure rate or latency stays above the deployment baseline | Provider connectivity, availability, and saturation |
| Directory failures, proof failures, or recovery latency persist after a rollout | Membership view, node incarnation, Directory transitions, related traces |
| Mailbox queues grow with RPC latency or notification rejection | Admission budgets, overloaded actors, slow consumers |
| Expected instance telemetry disappears or Collector export fails | Process health and the collection path independently |

Choose thresholds and sustained windows from load tests and service SLOs.
Validate the alert notification route with a controlled failure. A
Collector scrape marked `up` means Prometheus can reach the exporter.
Exporters can retain stale samples until expiration. Pair missing-data
alerts with independent node probes.

## Verify and Troubleshoot

1. Start the Collector and confirm Prometheus shows its scrape target as UP.
2. Start each instrumented Lakona process with its own resource identity.
   Generate real client traffic, Actor calls, and session activity. Allow at
   least one SDK metric export interval plus a scrape interval. The .NET OTLP
   metric export interval defaults to 60 seconds. For a local smoke check,
   `OTEL_METRIC_EXPORT_INTERVAL=5000` shortens it to five seconds.
3. Inspect `http://otel-collector:9464/metrics` from the monitoring network.
   Confirm Lakona metrics from each expected `job`/`instance`, then confirm
   they appear in Grafana. Idle or role-specific counters may not exist yet.
4. Check Collector debug output for logs and sampled Actor/Cluster activities
   from the exercised paths. In production, verify the same records in the
   configured durable backends.
5. Check `/_lakona/health/ready` independently on each node through its allowed
   management interface. See [Configuration](./configuration.md#management-http)
   for listener and loopback restrictions.

| Symptom | Check |
| --- | --- |
| No telemetry at all | SDK registrations in the running stable host, process environment, Collector DNS, firewall, port and protocol |
| Runtime metrics arrive but Lakona metrics do not | `AddMeter` uses the [scope catalog](#instrumentation-scopes) and traffic exercises the relevant role |
| Metrics work but traces do not | `AddSource`, trace sampling, activity-producing work, and the Collector traces pipeline |
| Logs missing | `AddOpenTelemetry` logging provider, application log-level filters, and the logs pipeline. See [Logging](./logging.md) |
| Nodes merge or disappear from panels | Unique resource instance ids, exporter labels, scrape label preservation, and dashboard filters |
| Readiness works but charts are empty | Probe success is independent of SDK export. Inspect each hop from process to backend |

The [OTLP .NET exporter configuration](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/README.md)
documents export intervals and environment variables. Keep production sampling
and log levels explicit so telemetry volume remains bounded.

### Management Configuration

Telemetry export needs no Hotfix admin routes. Configure
[management HTTP](configuration.md#management-http) separately for
`GET /_lakona/health/live` and `GET /_lakona/health/ready`.

Startup rejects the removed `Lakona:Observability` section. There are
no compatibility aliases for the old `/_lakona/diagnostics/*` routes.

## Instrumentation Scopes

Use `Lakona.Game.Server.Observability.LakonaGameServerTelemetry` as the
stable catalog of meter and activity-source names.

| Scope | Signals | What to look for |
| --- | --- | --- |
| `Lakona.Game.Actor` | Metrics and traces | [Activations and queued work](#actors-and-timers) |
| `Lakona.Game.Timer` | Metrics | [Active timers and capacity](#actors-and-timers) |
| `Lakona.Game.Session` | Metrics | [Session counts](#session-population) and [notification failures](#notifications-and-replay) |
| `Lakona.Game.ReliablePush` | Metrics | [Gaps in replay history](#notifications-and-replay) |
| `Lakona.Game.Cluster` | Metrics and traces | [Membership and routing](#cluster-control-plane) |
| `Lakona.Rpc.Server` | Metrics | [Request outcomes and queue delay](#rpc-requests) |

Game metric names use `lakona.game.*`. RPC request metrics use
`lakona.rpc.server.*`. Population gauges omit Actor, session, timer, and
other high-cardinality IDs.

### Actors and Timers

The Actor meter emits `lakona.game.actor.activation.active`,
`lakona.game.actor.activation.metadata`, and
`lakona.game.actor.activation.released`. Actor Directory removes released
records instead of retaining tombstones, so the released gauge is currently
zero by design. The metadata gauge reports recoverable claims held by the local
`ActorActivationCatalog`.

`lakona.game.actor.mailbox.queue.length` counts messages waiting across
all local mailboxes. Compare it with `lakona.game.actor.call.timeout` and
RPC latency when work starts to queue.

`lakona.game.timer.active` counts active timers. Compare it with
`lakona.game.timer.heap.entries` and `lakona.game.timer.heap.stale` to
distinguish live registrations from heap entries waiting for compaction.
`lakona.game.timer.capacity.rejected` counts registrations rejected at
the [process limit](configuration.md#timers).

Actor mailbox metrics and trace listeners are diagnostic only. Listener
exceptions cannot reject accepted work, replace the business outcome, stop
the mailbox or keep its admission token. A failed listener can lose samples.

### Session Population

All six gauges share the prefix `lakona.game.session`.

| Suffix | Local population |
| --- | --- |
| `total` | All sessions retained by the registry |
| `active` | Active Game Sessions |
| `connection.active` | Active connections attached to Game Sessions |
| `disconnected` | Disconnected sessions |
| `resumable` | Sessions eligible to resume |
| `terminated` | Terminal records still retained |

The gauges share a lazily refreshed
snapshot per telemetry instance. A successful refresh is reused for one second
from completion, measured with the registered `TimeProvider`'s monotonic clock.
Concurrent callbacks serialize refreshes. No background sampler runs when the
gauges are not collected. A failed refresh propagates to the collector and does
not renew the cache, so the next callback can retry.

Direct `IGameSessionRegistry.GetDiagnosticsSnapshot()` calls still scan current
state. The in-memory registry enumerates sessions without copying the reference
collection and reads each session under its state lock. This is not an atomic
whole-registry snapshot. Population gauges may lag state changes by the reuse
window plus scan time. A collection crossing expiry can observe two snapshots.
Base admission and resume decisions on current lifecycle state.

### Notifications and Replay

The `Lakona.Game.Session` meter emits
`lakona.game.notification.backpressure` whenever notification admission is
rejected. Its bounded `lakona.game.notification.reason` tag distinguishes
`session_capacity`, `process_capacity`, and `pending_bytes`. It never carries a
session, owner, callback, or gateway identifier.

`Lakona.Game.Session` also emits `lakona.game.notification.send_failure` for
each exception from local callback dispatch, excluding requested cancellation.
It has no tags. `Lakona.Game.ReliablePush` emits
`lakona.game.reliable_push.continuity_lost` once per failed coverage check.
`reason=handshake` indicates the session could not resume at the offered
cursor. `reason=replay` indicates missing history at the recovery heartbeat.
Routine history eviction produces neither a warning nor a continuity failure.
Track producer backpressure separately from replay coverage and send failures.

The local notification dispatcher logs send failures
with `SessionId`, numeric `ServiceId`/`MethodId`, and `ExceptionType`. The outer
background router uses the same safe warning policy for delivery exceptions,
including faults that occur before callback dispatch. `Stage` distinguishes
`send` from `background_delivery`. The router does not attach callback method
identifiers it does not own. Failure warnings are limited to one per dispatcher
and one per router per 30 seconds across all sessions. A propagated send failure
can therefore produce one warning at each boundary, while the send-failure
counter records it only once at the dispatcher. Requested cancellation produces
neither failure warnings nor send-failure counts. These warnings use the application's
logger factory and omit owner identity, payload, tickets, and exception text or
stack (which may contain sensitive serializer data). Session ids are log fields,
never metric labels. A sampled send warning does not identify every affected
session. Correlate it with request logs and the unthrottled counters.

See [notification budgets](configuration.md#notifications) for queue
limits and [replay history](configuration.md#replay-history) for the
independent retention limits.

### Cluster Control Plane

| Signal | Kind | Tags or activity name |
| --- | --- | --- |
| `lakona.game.cluster.membership.table.operation` | Counter | bounded `lakona.game.cluster.operation` and `lakona.game.cluster.outcome` tags |
| `lakona.game.cluster.membership.table.operation.duration` | Histogram, seconds | same bounded operation and outcome tags |
| `lakona.game.cluster.membership.lifecycle` | Counter | `lakona.game.cluster.membership.state`: `joining`, `active`, `stopping`, `dead`, `fenced`, or `table_unavailable` |
| `lakona.game.cluster.membership.joining.count` | Histogram | occupied Joining slots before each periodic maintenance decision |
| `lakona.game.cluster.membership.joining.oldest_age` | Histogram, seconds | age since the oldest Joining process started, zero when empty. Only the elected Active node samples these values. Age alone never revokes a slot |
| `lakona.game.cluster.actor_directory.transition.duration` | Histogram, seconds | `lakona.game.cluster.outcome`: `success`, `failure`, or `cancelled`. `lakona.game.cluster.actor_directory.mode`: `handoff` or `recovery` |
| `lakona.game.cluster.actor_directory.failure` | Counter | `lakona.game.cluster.reason`: `unavailable` or `conflict` |
| `lakona.game.cluster.actor_request.proof_failure` | Counter | `lakona.game.cluster.reason`: `cluster_incarnation`, `local_node`, `target_node`, `node_incarnation`, `membership_view`, `directory_unavailable`, or `activation` |
| `cluster.membership.table` | Activity | one Membership Table operation |
| `cluster.actor_directory.transition` | Activity | one Actor Directory range transition |

These instruments intentionally omit node, actor, route, and exception text
from metric labels. Put those details in sampled activities or structured
logs. Alert on readiness separately. `/_lakona/health/ready` becomes unhealthy
when distributed admission is closed because current authority is absent.

### RPC Requests

Request frames and permits are returned before terminal measurements.
Each metric is attempted independently. An exception in a synchronous
listener can lose a sample for that listener or others, but cannot change
the response, suppress the next metric, or consume a concurrency slot.
Listeners must return promptly. A failure while publishing an instrument
can disable that instrument for the lifetime of the process.

The `Lakona.Rpc.Server` meter emits one `request.started` counter for every
request accepted by a Session and exactly one `request.outcome` counter plus
`request.duration` sample when that request reaches a terminal state. The
bounded `lakona.rpc.request.outcome` values are `response`, `canceled`,
`connection_closed`, and `failure`. `lakona.rpc.response.status_code` is
present when a response status is known. Requests that enter the Session
concurrency budget also emit `request.queue.duration`.

Route classification is captured once at Session admission and reused for all
four metrics, including overload, cancellation and disconnect outcomes. Registered
routes retain numeric `lakona.rpc.service.id` and `lakona.rpc.method.id` tags.
Unregistered service/method pairs instead carry `lakona.rpc.route=unknown` and
omit both numeric tags, so arbitrary wire ids cannot create new route categories.
Late registration does not change the category of an already admitted request.
Dispatch still uses the current registry. A registered handler returning `NotFound`
retains its registered identity. Outcome/status tags remain independent of route
classification. All request metrics retain `rpc.system=lakona`.

Original service, method, request and connection ids remain in structured request
logs. Requests interrupted before dispatch, including cancellation while waiting
for concurrency, retain these ids in a Trace-level interruption log. Metric labels
are bounded by registered routes and fixed unknown/outcome/status categories.
Exporter storage and retention settings determine their actual memory footprint.
