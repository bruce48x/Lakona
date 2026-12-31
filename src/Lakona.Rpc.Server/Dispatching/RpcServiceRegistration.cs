using System.ComponentModel;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Server;

/// <summary>
///     Generated-support registration for one RPC service.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcServiceRegistration<TService>
    where TService : class
{
    private const string InvalidRequestPayloadMessage = "RPC request payload is invalid.";
    private readonly Func<RpcSession, TService> _activate;
    private readonly RpcServiceRegistry _registry;
    private readonly int _serviceId;
    private readonly string? _serviceName;

    internal RpcServiceRegistration(
        RpcServiceRegistry registry,
        int serviceId,
        string? serviceName,
        Func<RpcSession, TService> activate)
    {
        _registry = registry;
        _serviceId = serviceId;
        _serviceName = serviceName;
        _activate = activate;
    }

    public void RegisterNotificationName(int methodId, string displayName) =>
        _registry.RegisterNotificationName(_serviceId, methodId, displayName);

    public void Register<TRequest>(
        int methodId,
        Func<TService, TRequest, CancellationToken, ValueTask> invoke,
        string? methodName = null)
    {
        if (invoke is null) throw new ArgumentNullException(nameof(invoke));

        _registry.Register(
            _serviceId,
            methodId,
            async (session, request, cancellationToken) =>
            {
                if (!TryDeserializeRequest(session, request, out TRequest argument, out var badRequestResponse))
                {
                    return badRequestResponse;
                }

                var service = Activate(session, request, argument, cancellationToken);
                await invoke(service, argument, cancellationToken).ConfigureAwait(false);
                return RpcServerResponse.Encode(request.RequestId, RpcStatus.Ok, ReadOnlyMemory<byte>.Empty,
                    snapshot: session.PayloadLogger?.Capture<object?>(null));
            },
            _serviceName,
            methodName, typedRequest: true);
    }

    public void Register<TRequest, TResponse>(
        int methodId,
        Func<TService, TRequest, CancellationToken, ValueTask<TResponse>> invoke,
        string? methodName = null)
    {
        if (invoke is null) throw new ArgumentNullException(nameof(invoke));

        _registry.Register(
            _serviceId,
            methodId,
            async (session, request, cancellationToken) =>
            {
                if (!TryDeserializeRequest(session, request, out TRequest argument, out var badRequestResponse))
                {
                    return badRequestResponse;
                }

                var service = Activate(session, request, argument, cancellationToken);
                using var scope = session.OpenServiceScope?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                TResponse result;
                try
                {
                    result = await invoke(service, argument, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when ((scope is not null || session.ServiceExceptionHandler is not null) &&
                                              !cancellationToken.IsCancellationRequested &&
                                              error is not RpcBadRequestException)
                {
                    var context = new RpcServiceExceptionContext(
                        error, _serviceName, methodName, request.RequestId, typeof(TResponse));
                    if (!session.TryMapServiceException(request, context, scope, out result))
                        return RpcServerResponse.InternalError(request.RequestId);
                }

                return RpcServerResponse.Serialize(request.RequestId, session.Serializer, result, session.PayloadLogger?.Capture(result));
            },
            _serviceName,
            methodName, typedRequest: true);
    }

    private TService Activate<TRequest>(
        RpcSession session, RpcRequestFrame request, TRequest argument, CancellationToken cancellationToken)
    {
        if (session.PayloadLogger is { } logging)
            session.LogRequestReceived(request, logging.Capture(argument));

        // Deserializers, diagnostics and the service factory can all execute user code.
        cancellationToken.ThrowIfCancellationRequested();
        var service = _activate(session);
        cancellationToken.ThrowIfCancellationRequested();
        return service;
    }

    private static bool TryDeserializeRequest<TRequest>(
        RpcSession session,
        RpcRequestFrame request,
        out TRequest argument,
        out RpcServerResponse badRequestResponse)
    {
        try
        {
            argument = session.Serializer.Deserialize<TRequest>(request.Payload.Memory)
                ?? throw new InvalidOperationException("The RPC request payload deserialized to null.");
            badRequestResponse = default;
            return true;
        }
        catch (Exception exception)
        {
            session.LogInvalidRequestPayload(request, exception);
            argument = default!;
            badRequestResponse = RpcServerResponse.Encode(
                request.RequestId,
                RpcStatus.BadRequest,
                ReadOnlyMemory<byte>.Empty,
                InvalidRequestPayloadMessage);
            return false;
        }
    }

}
