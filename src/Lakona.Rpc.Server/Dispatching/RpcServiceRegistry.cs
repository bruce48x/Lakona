using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Server;

/// <summary>
///     Generated-binder handler for one decoded request in a session.
/// </summary>
/// <remarks>
///     Runtime-internal handler wiring. Regular applications should define RPC contracts and service
///     implementations, then let generated binders register handlers.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
internal delegate ValueTask<RpcServerResponse> RpcSessionHandler(RpcSession session, RpcRequestFrame req, CancellationToken ct);

[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask<RpcRawResult> RpcRawHandler(
    RpcConnectionInfo connection,
    RpcNotificationChannel notifications,
    ReadOnlyMemory<byte> payload,
    CancellationToken cancellationToken);

[EditorBrowsable(EditorBrowsableState.Never)]
public delegate ValueTask RpcRawWriterHandler(
    RpcConnectionInfo connection,
    RpcNotificationChannel notifications,
    ReadOnlyMemory<byte> payload,
    IBufferWriter<byte> response,
    CancellationToken cancellationToken);

/// <summary>
///     Registry used by generated service binders to connect service ids and method ids to runtime handlers.
/// </summary>
/// <remarks>
///     Generated-support API. Regular server applications should use <see cref="RpcServerHostBuilder"/> and
///     generated binders instead of hand-writing handler registrations.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcServiceRegistry
{
    private sealed class Registrations
    {
        internal ConcurrentDictionary<(int, int), RpcServiceRegistryEntry> Entries { get; }
        internal ConcurrentDictionary<(int, int), string> Notifications { get; }
        internal HashSet<int> ScopedServices { get; }

        internal Registrations()
        {
            Entries = new();
            Notifications = new();
            ScopedServices = [];
        }

        internal Registrations(Registrations source)
        {
            Entries = new(source.Entries);
            Notifications = new(source.Notifications);
            ScopedServices = new(source.ScopedServices);
        }
    }

    private readonly object _gate = new();
    private volatile Registrations _registrations;
    private long _revision;
    private bool _sealed;

    public RpcServiceRegistry() : this(new Registrations()) { }
    private RpcServiceRegistry(Registrations registrations) => _registrations = registrations;

    /// <summary>
    /// Runs a synchronous generated binder against a private snapshot. All registrations
    /// become visible together on success. Do not retain the supplied registry.
    /// </summary>
    public void RegisterBatch(Action<RpcServiceRegistry> bind)
    {
        ArgumentNullException.ThrowIfNull(bind);
        RpcServiceRegistry staged;
        long revision;
        lock (_gate)
        {
            EnsureWritable();
            revision = _revision;
            staged = new RpcServiceRegistry(new Registrations(_registrations));
        }
        try
        {
            bind(staged);
        }
        finally
        {
            lock (staged._gate) staged._sealed = true;
        }
        lock (_gate)
        {
            EnsureWritable();
            if (revision != _revision)
                throw new InvalidOperationException("RPC registrations changed while binding generated services.");
            _registrations = staged._registrations;
            _revision++;
        }
    }

    private void EnsureWritable()
    {
        if (_sealed)
            throw new InvalidOperationException("The generated RPC registration batch has ended.");
    }

    internal void RegisterNotificationName(int serviceId, int methodId, string name)
    {
        lock (_gate)
        {
            EnsureWritable();
            _registrations.Notifications[(serviceId, methodId)] = name;
            _revision++;
        }
    }

    internal string ResolveNotificationName(int serviceId, int methodId) =>
        _registrations.Notifications.TryGetValue((serviceId, methodId), out var name) ? name : $"{serviceId}:{methodId}";

    public bool IsEmpty => _registrations.Entries.IsEmpty;

    internal void Register(
        int serviceId,
        int methodId,
        RpcSessionHandler handler,
        string? serviceName = null,
        string? methodName = null,
        bool typedRequest = false)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        var key = (serviceId, methodId);
        var entry = new RpcServiceRegistryEntry(
            handler,
            new RpcMethodDescriptor(serviceId, methodId, serviceName, methodName), typedRequest);
        lock (_gate)
        {
            EnsureWritable();
            if (!_registrations.Entries.TryAdd(key, entry))
                throw new InvalidOperationException($"RPC method {serviceId}:{methodId} is already registered.");
            _revision++;
        }
    }

    public RpcServiceRegistration<TService> RegisterPerConnection<TService>(
        int serviceId,
        Func<RpcConnectionInfo, RpcNotificationChannel, TService> factory,
        string? serviceName = null)
        where TService : class
    {
        if (factory is null) throw new ArgumentNullException(nameof(factory));

        var registration = new RpcServiceRegistration<TService>(
            this,
            serviceId,
            serviceName,
            session => session.GetOrAddScopedService(
                serviceId,
                current => factory(
                    current.ConnectionInfo,
                    new RpcNotificationChannel(current))));
        lock (_gate)
        {
            EnsureWritable();
            if (!_registrations.ScopedServices.Add(serviceId))
                throw new InvalidOperationException($"RPC service {serviceId} is already registered.");
            _revision++;
        }

        return registration;
    }

    public RpcServiceRegistration<TService> RegisterSingleton<TService>(
        int serviceId,
        TService instance,
        string? serviceName = null)
        where TService : class
    {
        if (instance is null) throw new ArgumentNullException(nameof(instance));

        return new RpcServiceRegistration<TService>(
            this,
            serviceId,
            serviceName,
            _ => instance);
    }

    public void RegisterRaw(
        int serviceId,
        int methodId,
        RpcRawHandler handler,
        string? serviceName = null,
        string? methodName = null)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));

        Register(
            serviceId,
            methodId,
            async (session, request, cancellationToken) =>
            {
                var result = await handler(
                        session.ConnectionInfo,
                        new RpcNotificationChannel(session),
                        request.Payload.Memory,
                        cancellationToken)
                    .ConfigureAwait(false);
                return RpcServerResponse.Encode(
                    request.RequestId,
                    result.Status,
                    result.Payload,
                    result.ErrorMessage);
            },
            serviceName,
            methodName);
    }

    public void RegisterRawWriter(
        int serviceId,
        int methodId,
        RpcRawWriterHandler handler,
        string? serviceName = null,
        string? methodName = null)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));

        Register(
            serviceId,
            methodId,
            (session, request, cancellationToken) => RpcServerResponse.WriteAsync(
                request.RequestId,
                response => handler(
                    session.ConnectionInfo,
                    new RpcNotificationChannel(session),
                    request.Payload.Memory,
                    response,
                    cancellationToken)),
            serviceName,
            methodName);
    }

    internal bool TryGetHandler(int serviceId, int methodId, out RpcSessionHandler handler)
    {
        if (_registrations.Entries.TryGetValue((serviceId, methodId), out var entry))
        {
            handler = entry.Handler;
            return true;
        }

        handler = null!;
        return false;
    }

    public bool TryGetDescriptor(int serviceId, int methodId, out RpcMethodDescriptor descriptor)
    {
        if (_registrations.Entries.TryGetValue((serviceId, methodId), out var entry))
        {
            descriptor = entry.Descriptor;
            return true;
        }

        descriptor = null!;
        return false;
    }

    internal bool IsTypedRequest(int serviceId, int methodId) =>
        _registrations.Entries.TryGetValue((serviceId, methodId), out var entry) && entry.TypedRequest;

    internal string ResolveDisplayName(int serviceId, int methodId) =>
        _registrations.Entries.TryGetValue((serviceId, methodId), out var entry) ? entry.DisplayName : $"{serviceId}:{methodId}";

    private sealed record RpcServiceRegistryEntry(
        RpcSessionHandler Handler,
        RpcMethodDescriptor Descriptor, bool TypedRequest)
    {
        internal string DisplayName { get; } = Descriptor.DisplayName;
    }
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record RpcMethodDescriptor(
    int ServiceId,
    int MethodId,
    string? ServiceName,
    string? MethodName)
{
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ServiceName) && !string.IsNullOrWhiteSpace(MethodName))
            {
                return ServiceName + "." + MethodName;
            }

            if (!string.IsNullOrWhiteSpace(ServiceName))
            {
                return ServiceName;
            }

            if (!string.IsNullOrWhiteSpace(MethodName))
            {
                return MethodName;
            }

            return ServiceId + ":" + MethodId;
        }
    }
}
