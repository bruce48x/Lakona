# Logging

Lakona emits structured events through `Microsoft.Extensions.Logging`.
To follow a request through a Game server, first enable `Trace` for
`Lakona.Game.Rpc`. This shows the method, request ID, status, and timing
without DTO contents by default. For calls between nodes, use
`Lakona.Game.Cluster.Rpc`.

- To find an event, start with [categories and filters](#levels-categories-and-structured-state).
- To inspect message contents, review [payload logging and redaction](#request-and-response-dto-logging).
- To change where events go, choose the [integration point](#integration-points)
  for your application.

## Integration Points

| Application | Where to configure logging | Lifetime owner |
| --- | --- | --- |
| [Game server](#game-server) | `LakonaGameServerBuilder.ConfigureLogging` | Server host |
| [Game client](#game-clients) | `LakonaGameClientOptions.LoggerFactory` | Client application |
| [Standalone RPC server](#standalone-rpc-applications) | `RpcServerHostBuilder.UseLoggerFactory` | Server application |
| [Standalone RPC client](#standalone-rpc-applications) | `RpcClientOptions.LoggerFactory` | Client application |

### Ownership Boundary

Lakona chooses the event message, level, category, structured fields, and
exception. It passes the application's `ILoggerFactory` through Game, RPC,
and cluster components. Without a provider, the runtime produces no
external output. Standalone RPC uses a null fallback if no factory is set.

The application selects and installs providers. It controls levels,
filters, sinks, formatting, enrichment, rolling, retention, and redaction.
Provider packages belong in application projects. The standard `ILogger`,
`ILoggerFactory`, `ILoggerProvider`, and `ILoggingBuilder` contracts cover
Console, Serilog, NLog, OpenTelemetry, game-engine adapters, and custom
providers. There is no `Lakona.Logging` package or private event buffer.

### Generated Project Default

Generated servers and the Console, Godot, and ordinary Unity clients
install `Microsoft.Extensions.Logging.Console` and call `AddSimpleConsole`.
Replace that registration and its package reference at the composition
root to change providers. Leave the `Lakona.Rpc.Client` and
`Lakona.Rpc.Server` runtime packages unchanged.

The generated Unity player uses `NullLoggerFactory.Instance` for
`UNITY_WEBGL` or `UNITY_MINIGAME` builds outside the Editor. The Console
provider starts a background writer. Supply a [host logger](#unity-or-another-engine-logger)
that works on the player loop if the target cannot run background threads.

## Levels, Categories, and Structured State

Normal request, completion, and notification events use `Trace`. A
`Debug` threshold hides them. Warnings and errors keep their own levels.
Use the category for the process and channel you are investigating.

| Traffic or event | Category |
| --- | --- |
| Client-facing Game server requests, responses, and outgoing notifications | `Lakona.Game.Rpc` |
| Inbound and outbound Game cluster RPC | `Lakona.Game.Cluster.Rpc` |
| RPC client requests, including those under the Game client | `Lakona.Rpc.Client.Request` |
| Standalone RPC server requests | `Lakona.Rpc.Server.Request` |
| Game client connection-state subscriber failures | `Lakona.Game.Client.Connection` |

Use the Game server category names above when migrating existing overrides.
Unity and Godot clients configure their filters in the client process.
Connection-state subscriber failures are isolated and logged at `Error`
with `PreviousState`, `CurrentState`, and the exception. The RPC runtime
logs these failures under `Lakona.Rpc.Client.Request`.

### Filters

Set a broad default and override the `"Lakona"` prefix to keep application
and framework events at different levels.

```csharp
logging.SetMinimumLevel(LogLevel.Warning);
logging.AddFilter("Lakona", LogLevel.Information);
```

For a Game server, place host filters in the top-level `Logging` section.
Use `Lakona:Logging` for payload options.

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "Lakona": "Information"
    }
  }
}
```

Keep provider-specific configuration such as `Serilog` or `NLog.config`
in the application. A provider can filter again after the Microsoft
logging filters.

`LoggerFactory.Create` in a standalone client does not automatically
read configuration. Install `Microsoft.Extensions.Logging.Configuration`
and use `logging.AddConfiguration(configuration.GetSection("Logging"))`
to read filters from that section.

### Reading an RPC Event

The `RpcMethod` field gives the registered contract and method name.
Correlate a request and its completion with `connectionId` and `requestId`.
Text output places the method first and labels the numeric fields.

```text
RPC request completed Shared.ILoginService.LoginAsync requestId=5 status=Ok serviceId=2 methodId=2 connectionId=... elapsedMs=0.8
```

Structured property names remain unchanged. Generated client descriptors
provide the same local display name. Generated notifications identify the
callback contract and method. Cluster descriptors name transport operations
such as `ActorDirectory.Lookup` and `ClusterActor.Ask`. The latter can
carry a call to any of several Actor behavior methods.

Names stay local. Generated descriptors prepare names at static
initialization and the server registry caches names on registration.
Disabled Trace paths skip normal name resolution. Unknown routes,
notifications, and unnamed descriptors fall back to numeric IDs such as
`serviceId:methodId`. The runtime does not cache unknown wire IDs.

Existing two-ID `RpcMethod` constructors remain supported. Rebuild clients
with the matching Core and analyzer packages to get generated names. A
handwritten descriptor can pass service and method names to the
four-argument constructor. Avoid business logic or filters that depend
on internal implementation names.

## Request and Response DTO Logging

### Game Server Payloads

`Trace` shows lifecycle metadata. To add DTOs to those events, enable
`IncludePayload` on the same channel and restart the host. Both switches
default to `false`. Before enabling either, add the game's credential and
personal-data field names to `RedactedMembers` and check every downstream
provider. The example keeps payloads disabled while tracing client RPCs.

```json
{
  "Lakona": {
    "Logging": {
      "Rpc": {
        "IncludePayload": false,
        "MaxPayloadCharacters": 4096,
        "RedactedMembers": [ "Email", "Phone" ]
      },
      "ClusterRpc": { "IncludePayload": false }
    }
  },
  "Logging": {
    "LogLevel": {
      "Lakona.Game.Rpc": "Trace",
      "Lakona.Game.Cluster.Rpc": "Warning"
    }
  }
}
```

For client-facing DTOs, set `Lakona:Logging:Rpc:IncludePayload` to `true`
and keep `Logging:LogLevel:Lakona.Game.Rpc` at `Trace`. To inspect cluster
traffic, use `Lakona:Logging:ClusterRpc:IncludePayload` and set
`Lakona.Game.Cluster.Rpc` to `Trace` independently. Turn the corresponding
payload switch off to return to metadata alone.

### Standalone RPC Payloads

Assign `new RpcPayloadLoggingOptions { IncludePayload = true }` to
`RpcClientOptions.PayloadLogging` or `RpcServerHostBuilder.PayloadLogging`
on the endpoint being diagnosed. Enable `Trace` for its `.Request.Payload`
category, either `Lakona.Rpc.Client.Request.Payload` or
`Lakona.Rpc.Server.Request.Payload`. The same member redaction and size
limits apply before any provider receives the snapshot.

### Snapshot Timing and Limits

Each request, completion, or notification event appears once per endpoint.
When available, a bounded DTO snapshot is part of that event.

| Event | What the server can capture |
| --- | --- |
| Typed request | The DTO after successful decoding and before service execution. Invalid payloads and rejected requests keep their diagnostics. |
| Response | The result, including an exception-mapped result, before serialization. The completion event is logged after sending. |
| Typed notification | The sending endpoint can capture a typed DTO. Encoded sends, including `SendRawAsync<TPayload>`, log metadata and length only. The receiver can capture its normally decoded DTO. |
| Raw handler or untyped send | Metadata and length only, including for the raw Cluster Actor wire protocol. |

Snapshots read public instance fields and the compiler storage of public C#
auto-properties and anonymous properties. Computed getters and properties
without recognizable storage appear as `[property omitted]`. Snapshots skip
`JsonIgnore` members and replace case-insensitive `LoginToken`, `Password`, `Token`, `AccessToken`,
`RefreshToken`, `ResumeTicket`, `Secret`, and `Payload` members or dictionary
keys with `[redacted]`. Configured `RedactedMembers` add to that list. This is
name-based. A secret under an unlisted key can still appear in logs.
Providers must prevent the export of secrets, credentials, session tickets,
and personal data in both framework and application events.

Binary arrays are represented by length. Only arrays and exact `List<T>` and
`Dictionary<TKey, TValue>` instances are traversed. Other enumerable values,
including derived containers and single-use iterators, appear as
`[sequence omitted]`. Snapshots cap nesting at four levels,
collections at 32 items, and output at `MaxPayloadCharacters` (default
`4096`, range `64`–`65536`). Truncated diagnostic text may be invalid JSON.

Filtering happens before DTO traversal. Formatting failures produce a fixed
unavailable marker without exception details. Payload logging failures cannot
change the RPC result. Snapshotting completes synchronously before providers
receive the event, so queued providers do not retain DTOs, pooled frames, or
collectible Hotfix type metadata. Diagnostics do not invoke custom DTO getters,
consume iterators, or call the RPC codec a second time.

RPC client diagnostics are best effort. A failure to create a logger, check
its level or write an event does not prevent sending a request, replace
the decoded result or protocol status, or skip a notification handler.
The same isolation applies to server startup, request handling, notification
delivery and shutdown. A failed completion log after sending a reply preserves
that reply and the connection. Logging failures do not cause RPC retries.

## Game Server

`LakonaGameServerBuilder.ConfigureLogging` configures the root host. Game.Server
passes the resulting factory to framework services, client-facing RPC hosts,
and outbound cluster RPC clients. Applications do not configure those internal
clients separately.

The example adds a minimum level to the generated Console setup.
Keep your transport, serializer, and Membership registrations in the
same builder callback.

```csharp
using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.Logging;

return await LakonaGameServer.RunAsync(args, static server => server
    .ConfigureLogging(static logging =>
    {
        logging.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
        logging.SetMinimumLevel(LogLevel.Information);
    }));
```

The server host owns providers registered through this callback and disposes
them with the host. To combine providers, call multiple `Add...` extensions in
the same callback. To replace Console, remove `AddSimpleConsole` and install the
new provider package in the application project.

### Serilog

Install `Serilog.Extensions.Logging` and the required sinks, including
`Serilog.Sinks.Console` for the example. Register the configured logger
at the composition root.

```csharp
using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

var serilog = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .CreateLogger();

return await LakonaGameServer.RunAsync(args, server => server
    .ConfigureLogging(logging =>
        logging.AddSerilog(serilog, dispose: true)));
```

Sink selection, enrichment, filtering, file rolling, and retention stay in the
Serilog configuration.

### NLog

Install `NLog.Extensions.Logging` and register its provider in the server
application. Keep targets, rules, archives, and retention in NLog configuration.

```csharp
using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.Logging;
using NLog.Extensions.Logging;

return await LakonaGameServer.RunAsync(args, static server => server
    .ConfigureLogging(static logging =>
    {
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddNLog();
    }));
```

## Game Clients

Create one logger factory at application startup. `LakonaGameClientOptions`
forwards `LoggerFactory` to its internal `RpcClientOptions`. The Game
client and underlying RPC runtime share it across every replacement
connection during [recovery](session.md#game-client-lifecycle).

```csharp
using Lakona.Game.Client;
using Microsoft.Extensions.Logging;

using var clientLoggerFactory =
    LoggerFactory.Create(static logging =>
    {
        logging.AddSimpleConsole(options => options.SingleLine = true);
        logging.SetMinimumLevel(LogLevel.Information);
    });

var options = new LakonaGameClientOptions(CreateTransport, serializer)
{
    LoggerFactory = clientLoggerFactory
};
```

The client application owns the factory and its providers. Dispose them
at shutdown after all clients finish. In Unity, keep the factory in an
application-level object and dispose it from `OnApplicationQuit` or an
equivalent shutdown path. A scene change or reconnect can happen while
another connection still needs the factory.

Serilog and NLog use the same registration point.

```csharp
ILoggerFactory serilogFactory = LoggerFactory.Create(logging =>
    logging.AddSerilog(serilog, dispose: true));

ILoggerFactory nlogFactory = LoggerFactory.Create(static logging =>
    logging.AddNLog());
```

Choose provider versions that support the client target, particularly
Unity's .NET Standard 2.1 and C# 9.0 environment.

### Unity or Another Engine Logger

Supply an engine-compatible `ILoggerProvider` at the same root.
`UnityLoggerProvider` here is an application implementation.

```csharp
private static readonly ILoggerFactory ClientLoggerFactory =
    LoggerFactory.Create(static logging =>
    {
        logging.AddProvider(new UnityLoggerProvider());
        logging.SetMinimumLevel(LogLevel.Information);
    });
```

The provider should map `LogLevel` to the engine's severity methods, preserve
the category and exception, render structured state without losing field
names, and avoid calling engine APIs from unsupported threads. If the engine
requires main-thread logging, the provider owns that dispatch policy. The
Lakona runtime does not marshal log calls onto the render thread.

## Standalone RPC Applications

Pass the same application-owned factory directly to each RPC runtime.

```csharp
using Microsoft.Extensions.Logging;

using var loggerFactory = LoggerFactory.Create(static logging =>
    logging.AddSimpleConsole());

var clientOptions = new RpcClientOptions(transport, serializer)
{
    LoggerFactory = loggerFactory
};

var server = RpcServerHostBuilder.Create()
    .UseLoggerFactory(loggerFactory)
    .UseSerializer(serializer)
    .UseAcceptor(acceptor);
```

Omitting `LoggerFactory` or `UseLoggerFactory` selects the null fallback. The
RPC runtimes do not create a Console provider on the application's behalf.

To export these events alongside metrics and traces, see
[OpenTelemetry Setup](observability.md#opentelemetry-setup).
