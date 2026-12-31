# Lakona.Rpc Status and Error Model

A login RPC can complete with `RpcStatus.Ok` and still reject the
player's credentials. The status describes the RPC exchange. The reply
DTO describes the game's decision. A lost connection can leave the client
without either answer.

## Client Failure Taxonomy

| What the caller observes | How to handle it |
| --- | --- |
| A normal reply DTO | Inspect its business fields. Login rejection, inventory capacity, missing rooms, cooldowns, and matchmaking decisions belong here. |
| `RpcException` | The peer returned a non-`Ok` response. Branch on `RpcException.Status` and record the correlation IDs. |
| `OperationCanceledException` | Check the caller's cancellation or timeout policy. The server may already have accepted the work. |
| A transport exception, `ObjectDisposedException`, or `Disconnected` | Inspect the [connection lifetime](architecture.md#client-lifetime). Reconcile uncertain operations before retrying. |

Generated clients return the declared result and throw on framework
failure. Applications do not need a framework result union on every
method. Lakona cannot infer whether a call is idempotent and never
automatically retries a business RPC.

## Status Semantics

`RpcStatus` occupies one byte in the
[response envelope](wire-protocol-v1.md#response-frame). The numeric
values let long-lived clients classify failures without relying on
server exception types or message text.

| Byte | Status | Meaning and next action |
| ---: | --- | --- |
| `0` | `Ok` | Decode the declared reply. A `void` method has an empty payload. |
| `1` | `NotFound` | No handler matched `serviceId:methodId`. Check endpoint exposure, registration, and client/server versions before retrying. |
| `2` | `InternalError` | The server failed during processing. The handler may have changed state. Reconcile before repeating a non-idempotent operation. |
| `3` | `Overloaded` | The server could not admit the request, for example because the Session queue was full. Apply application backoff only if retrying is safe. |
| `4` | `BadRequest` | Check admission requirements and request encoding. Retrying unchanged input is unlikely to help. |
| `5` | `ProtocolError` | A frame violated the protocol or connection state machine. Usually the connection closes. A response requires a clear request ID. |

## Implementation Mapping

### Before Service Execution

1. An unknown frame type, malformed envelope, or illegal frame for the
   current state can end the connection before there is a request to
   answer. See [decode failure rules](wire-protocol-v1.md#decode-failure-rules).
2. Request gates run before handlers. An expected denial returns the
   chosen non-`Ok` status (default `BadRequest`). A gate exception returns
   `InternalError`. Neither invokes the handler or faults the Session
   solely because of the rejection.
3. A typed registration decodes the request before activating its service.
   Deserialization failure or a null request returns `BadRequest` with
   `RPC request payload is invalid.` The server logs request metadata and
   the exception type only. A generated-support handler can throw
   `RpcBadRequestException` when it detects invalid request content itself.

### Mapping Service Exceptions to a Declared Reply

Configure `RpcServerHostBuilder.UseServiceExceptionHandler` once for a
standalone RPC host. In a Lakona.Game project, register the delegate in
`Server.Hotfix` through `[HotfixConfigureServices]`. The Game host rejects
a `Server.App` registration at build time.
See the [Hotfix registration example](../hotfix/service-binding.md#map-a-service-exception-to-a-reply).

The handler receives the original exception, service and method names, request
ID, and declared response type. A non-null response assignable to that type
goes through normal typed serialization and reaches the client with RPC status
`Ok`. Without a handler, or if it returns null, returns an incompatible value,
or throws, the client receives the usual sanitized `InternalError`.

Mapping covers synchronous and awaited failures from typed methods that
declare a reply. Cancellation of the server request and explicit
`RpcBadRequestException` keep their existing paths. Gates, payload decoding,
service factory activation, response serialization, raw handlers, and void
methods are outside this hook. Game endpoints resolve the handler exclusively
from the request's leased Hotfix generation. If that generation has no handler,
an unhandled service exception produces `InternalError`.

### After the Handler Returns

A handler can finish and still fail to publish its notifications. When
the [publication barrier](../session.md#notification-and-response-publication-order)
fails after the handler returns, the server discards its prepared reply
and reports `InternalError` with the following message.

```text
RPC notification publication failed. The operation may have completed.
```

If both the handler and publication fail, the server keeps the original
handler failure and logs the publication error separately. An invalid
internal response, including an uninitialized result, also fails before
sending. A response write failure ends the Session without a second reply.

## Observability

Correlate `RequestId`, `ServiceId`, and `MethodId` from `RpcException`
with server request logs and the connection ID. Server logs record the
exception and failure phase for unexpected gate and handler failures,
including service exceptions mapped to a business reply. The ordinary
sanitized internal error is `RPC server failed to process the request.`
The overload response for a full queue uses this diagnostic.

```text
RPC server is overloaded; request queue is full.
```

Use `RpcException.Status` for decisions. Message text is diagnostic.
See [RPC logging](../logging.md#reading-an-rpc-event) and
[request metrics](../observability.md#rpc-requests).

## Contract Boundaries

This contract carries no business error-code protocol, server exception
types, or stack traces. Retry policy, per-method timeouts, authentication,
and authorization require application decisions. Do not add speculative
status codes for them.
