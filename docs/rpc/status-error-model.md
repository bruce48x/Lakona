# Lakona.Rpc Status and Error Model

## Contract

`RpcStatus` represents framework and infrastructure outcomes only. Business failures stay in business DTOs.

`RpcStatus` is encoded as one byte in the
[response envelope](wire-protocol-v1.md#response-frame). Its numeric values and
runtime meanings are listed below.

## Rationale

Long-lived client code needs machine-readable framework failure categories for
retry policy, observability, and deployment diagnosis without transporting .NET
exception types.

Application outcomes such as login failure, insufficient inventory space, room not found, cooldown not ready, and rejected matchmaking are expected business states. They should be modeled in normal response DTO fields, not in `RpcStatus`.

## Status Semantics

`Ok` (`0`)
: The service method completed successfully. The payload contains the serialized return DTO. `void` returns use an empty payload.

`NotFound` (`1`)
: No handler was found for the requested `serviceId:methodId`. Clients should usually not retry. This usually indicates client/server version mismatch, deployment drift, or missing service registration.

`InternalError` (`2`)
: The server failed internally while processing the request. This includes a
request-gate exception, a handler exception, a publication failure, or an invalid framework
response such as an uninitialized internal result. The server logs the full exception and failure phase.
The client receives a stable sanitized message through `RpcException`.
A publication failure after a handler returns reports
`RPC notification publication failed. The operation may have completed.`
The client must reconcile state before retrying a non-idempotent operation.

`Overloaded` (`3`)
: The server cannot currently accept the request, such as when a session request queue is full. Clients may apply application-owned backoff or retry only when the operation is safe to retry. The framework must not automatically retry RPC calls because it cannot know method idempotency.

`BadRequest` (`4`)
: The frame reached the RPC request layer, but the request content is invalid for the RPC contract. Examples include malformed request payload, deserialization failure, or request data that cannot be interpreted as the generated DTO shape. Generated typed registrations catch request deserialization failures before activating or invoking the service, log only request metadata and the exception type, and return the stable message `RPC request payload is invalid.`. Clients should usually not retry unchanged data.

`ProtocolError` (`5`)
: The peer violated the wire protocol or connection state machine. Examples include unknown frame type, invalid envelope shape, or a frame that is illegal in the current state. This usually should close the connection rather than return a normal response. Use this response status only when there is a clear request id to answer.

## Implementation Mapping

Request gates run before handlers. An expected denial returns the gate-selected
non-`Ok` status (default `BadRequest`); an unexpected exception returns
`InternalError` without invoking the handler. Both complete the request without
faulting the Session. A generated-support handler may throw
`RpcBadRequestException` when it independently detects invalid request content.
Other outcomes follow the status semantics above.

### Mapping service exceptions to a declared reply

Configure `RpcServerHostBuilder.UseServiceExceptionHandler` once for a
standalone RPC host. In a Lakona.Game project, register the delegate in
`Server.Hotfix` through `[HotfixConfigureServices]`. The Game host rejects
a `Server.App` registration at build time.
See the [Hotfix registration example](../hotfix/service-binding.md).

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

## Client Failure Taxonomy

Client code should treat these channels separately:

- `RpcException`: remote RPC framework failure, classified by `RpcException.Status`.
- `OperationCanceledException`: local caller cancellation or timeout policy.
- `ObjectDisposedException`, transport exceptions, and `Disconnected`: connection lifecycle failure.
- Business response DTOs: normal expected business failures.

Generated clients continue returning successful business DTOs and throwing `RpcException` for non-`Ok` framework responses. They should not introduce a framework result union for every RPC call.

## Observability

The server logs request-gate and handler exceptions with request id, service
id, method id, and connection id, including when a mapped business reply
succeeds. For an `InternalError`, the client receives the stable sanitized message
`RPC server failed to process the request.`.

For `Overloaded`, the response status should be machine-readable. The error message may stay short and safe, for example:

```text
RPC server is overloaded; request queue is full.
```

Client observability should rely on `RpcException.Status`, `RequestId`, `ServiceId`, and `MethodId`, not string matching against error messages.

## Non-Goals

This design does not add:

- A shared business error-code protocol.
- Automatic retry policy.
- Server exception type serialization.
- Stack trace transport to clients.
- Per-method timeout configuration.
- Authentication or authorization status codes.

Those belong in application DTOs or a separately justified framework contract;
they should not be added speculatively to `RpcStatus`.
