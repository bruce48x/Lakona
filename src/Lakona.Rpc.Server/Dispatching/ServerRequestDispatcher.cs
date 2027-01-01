using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Server;

internal sealed class ServerRequestDispatcher
{
    private readonly ILogger _logger;
    private readonly RpcServiceRegistry _registry;
    private readonly IReadOnlyList<IRpcSessionRequestGate> _requestGates;
    private readonly RpcConnectionChannel _connection;

    public ServerRequestDispatcher(
        RpcServiceRegistry registry,
        IReadOnlyList<IRpcSessionRequestGate>? requestGates,
        RpcConnectionChannel connection,
        ILogger logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _requestGates = requestGates ?? Array.Empty<IRpcSessionRequestGate>();
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RpcStatus> DispatchAsync(
        RpcSession session,
        RpcRequestFrame req,
        CancellationToken ct,
        long startedAt,
        Action? onEntered = null)
    {
        var deferReceived = session.PayloadLogger is not null && _registry.IsTypedRequest(req.ServiceId, req.MethodId);
        if (!deferReceived) session.LogRequestReceived(req);

        var admission = _requestGates.Count == 0 ? null :
            new RpcSessionRequestGateContext(session.ConnectionInfo, req.ServiceId, req.MethodId);
        RpcServerResponse? rejection;
        try { rejection = admission is null ? null : await EvaluateGatesAsync(admission, req, ct).ConfigureAwait(false); }
        catch
        {
            if (deferReceived) session.LogRequestReceived(req);
            throw;
        }
        Task<RpcStatus> work;
        if (rejection.HasValue)
        {
            if (deferReceived) session.LogRequestReceived(req);
            work = SendResponseAsync(session, req, rejection.Value, ct, startedAt);
        }
        else if (_registry.TryGetHandler(req.ServiceId, req.MethodId, out var sessionHandler))
        {
            work = DispatchRegistryHandlerAsync(session, req, sessionHandler, admission, ct, startedAt);
        }
        else
        {
            var notFound = RpcServerResponse.Encode(
                req.RequestId, RpcStatus.NotFound, ReadOnlyMemory<byte>.Empty,
                $"No handler for {req.ServiceId}:{req.MethodId}");
            work = SendResponseAsync(session, req, notFound, ct, startedAt);
        }

        // Only the FIFO start gate advances. The session keeps the request,
        // concurrency slot and budget until dispatch and its write have ended.
        onEntered?.Invoke();
        return await work.ConfigureAwait(false);
    }

    private async ValueTask<RpcServerResponse?> EvaluateGatesAsync(
        RpcSessionRequestGateContext context, RpcRequestFrame req, CancellationToken ct)
    {
        foreach (var gate in _requestGates)
        {
            ct.ThrowIfCancellationRequested();
            RpcSessionRequestGateResult result;
            try
            {
                result = await gate.EvaluateAsync(context, ct).ConfigureAwait(false);
                // A gate may finish normally after ignoring the Session cancellation.
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "RPC request gate={RequestGate} failed for {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}.",
                    gate.GetType().FullName,
                    ResolveRpcMethod(req),
                    req.RequestId,
                    req.ServiceId,
                    req.MethodId,
                    context.Connection.ConnectionId);
                return RpcServerResponse.InternalError(req.RequestId);
            }

            if (!result.Allowed)
                return RpcServerResponse.Encode(
                    req.RequestId, result.Status, ReadOnlyMemory<byte>.Empty, result.ErrorMessage);
        }

        return null;
    }

    public async Task SendOverloadedResponseAsync(uint requestId, CancellationToken ct)
    {
        using var response = RpcServerResponse.Encode(
            requestId, RpcStatus.Overloaded, ReadOnlyMemory<byte>.Empty,
            "RPC server is overloaded; request queue is full.");
        await _connection.SendAsync(response.Memory, ct).ConfigureAwait(false);
    }

    private async Task<RpcStatus> DispatchRegistryHandlerAsync(
        RpcSession session,
        RpcRequestFrame req,
        RpcSessionHandler sessionHandler,
        RpcSessionRequestGateContext? admission,
        CancellationToken ct,
        long startedAt)
    {
        using var publications = new RpcResponsePublicationScope(session.ConnectionId, admission);
        RpcServerResponse response;
        try
        {
            ct.ThrowIfCancellationRequested();
            response = await CompletePublicationsAsync(
                session, req, () => sessionHandler(session, req, ct), publications, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcBadRequestException exception)
        {
            _logger.LogWarning(
                "RPC request content was invalid for {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}; payloadBytes={PayloadLength}; exceptionType={ExceptionType}.",
                ResolveRpcMethod(req),
                req.RequestId,
                req.ServiceId,
                req.MethodId,
                session.ConnectionId,
                req.Payload.Length,
                exception.GetType().Name);
            response = RpcServerResponse.Encode(
                req.RequestId, RpcStatus.BadRequest, ReadOnlyMemory<byte>.Empty,
                "RPC request payload is invalid.");
        }
        catch (Exception ex)
        {
            LogHandlerFailure(session, req, ex);
            response = RpcServerResponse.InternalError(req.RequestId);
        }

        // A send failure must propagate, never become a second response.
        return await SendResponseAsync(session, req, response, ct, startedAt).ConfigureAwait(false);
    }

    private async Task<RpcStatus> SendResponseAsync(
        RpcSession session, RpcRequestFrame req, RpcServerResponse response, CancellationToken ct, long startedAt)
    {
        using (response)
        {
            await _connection.SendAsync(response.Memory, ct).ConfigureAwait(false);
            LogRequestCompleted(session, req, response.Status, GetElapsedTime(startedAt), response.ErrorMessage, response.Memory.Length, response.PayloadSnapshot);
            return response.Status;
        }
    }

    private async ValueTask<RpcServerResponse> CompletePublicationsAsync(
        RpcSession session, RpcRequestFrame req,
        Func<ValueTask<RpcServerResponse>> invoke, RpcResponsePublicationScope publications, CancellationToken ct)
    {
        RpcServerResponse result;
        try { result = await invoke().ConfigureAwait(false); }
        catch
        {
            // A secondary publication error must not mask the handler's original failure.
            try { await publications.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception error) when (!ct.IsCancellationRequested) { LogPublicationFailure(session, req, error); }
            throw;
        }
        try
        {
            await publications.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            result.Dispose();
            ct.ThrowIfCancellationRequested();
            LogPublicationFailure(session, req, error);
            return RpcServerResponse.Encode(req.RequestId, RpcStatus.InternalError, ReadOnlyMemory<byte>.Empty,
                "RPC notification publication failed. The operation may have completed.");
        }
        _ = result.Memory; // Reject an uninitialized internal response before sending.
        return result;
    }

    private void LogPublicationFailure(RpcSession session, RpcRequestFrame req, Exception error)
    {
        _logger.LogError(error,
            "RPC notification publication failed for {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}.",
            ResolveRpcMethod(req), req.RequestId, req.ServiceId, req.MethodId, session.ConnectionId);
    }

    private static TimeSpan GetElapsedTime(long startedAt)
    {
        return Stopwatch.GetElapsedTime(startedAt);
    }

    private void LogRequestCompleted(
        RpcSession session,
        RpcRequestFrame req,
        RpcStatus status,
        TimeSpan elapsed,
        string? errorMessage, int responseFrameBytes, string? snapshot)
    {
        if (status == RpcStatus.Ok)
        {
            if (snapshot is not null)
            {
                session.PayloadLogger!.Trace("RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId} elapsedMs={ElapsedMs}; responseFrameBytes={ResponseFrameBytes} payload={Payload}",
                    ResolveRpcMethod(req), req.RequestId, status, req.ServiceId, req.MethodId, session.ConnectionId, elapsed.TotalMilliseconds, responseFrameBytes, snapshot);
                return;
            }
            if (!_logger.IsEnabled(LogLevel.Trace)) return;
            _logger.LogTrace(
                "RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId} elapsedMs={ElapsedMs}; responseFrameBytes={ResponseFrameBytes}.",
                ResolveRpcMethod(req),
                req.RequestId,
                status,
                req.ServiceId,
                req.MethodId,
                session.ConnectionId,
                elapsed.TotalMilliseconds, responseFrameBytes);
            return;
        }

        _logger.LogWarning(
            "RPC request completed {RpcMethod} requestId={RequestId} status={Status} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId} elapsedMs={ElapsedMs}; responseFrameBytes={ResponseFrameBytes} error={ErrorMessage}",
            ResolveRpcMethod(req),
            req.RequestId,
            status,
            req.ServiceId,
            req.MethodId,
            session.ConnectionId,
            elapsed.TotalMilliseconds,
            responseFrameBytes,
            errorMessage);
    }

    internal void LogHandlerFailure(RpcSession session, RpcRequestFrame req, Exception ex)
    {
        _logger.LogError(
            ex,
            "RPC handler failed for {RpcMethod} requestId={RequestId} serviceId={ServiceId} methodId={MethodId} connectionId={ConnectionId}.",
            ResolveRpcMethod(req),
            req.RequestId,
            req.ServiceId,
            req.MethodId,
            session.ConnectionId);
    }

    private string ResolveRpcMethod(RpcRequestFrame req)
    {
        return _registry.ResolveDisplayName(req.ServiceId, req.MethodId);
    }

}
