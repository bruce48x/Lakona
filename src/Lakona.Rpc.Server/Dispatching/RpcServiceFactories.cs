using System.ComponentModel;
using System.Reflection;

namespace Lakona.Rpc.Server;

/// <summary>Resolves implementation factories for the generated assembly binder.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcServiceFactories
{
    private readonly Assembly _assembly;
    private readonly Type[] _candidates;

    public RpcServiceFactories(Assembly assembly, params Type[] clientProxies)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(clientProxies);
        _assembly = assembly;
        var excluded = clientProxies.ToHashSet();
        _candidates = assembly.GetTypes().Where(type => !type.IsAbstract && !type.IsInterface &&
            !type.IsNested && !type.ContainsGenericParameters && !excluded.Contains(type)).ToArray();
    }

    public Func<RpcConnectionInfo, TService> Create<TService>()
    {
        var type = Resolve(typeof(TService));
        var ctor = type.GetConstructor(Type.EmptyTypes) ??
            throw new InvalidOperationException($"No public parameterless constructor found for service implementation '{type.FullName}'.");
        return _ => (TService)ctor.Invoke(null);
    }

    public Func<TNotification, TService> Create<TService, TNotification>()
    {
        var type = Resolve(typeof(TService));
        var notification = typeof(TNotification);
        var candidates = type.GetConstructors().Where(ctor =>
            ctor.GetParameters() is [var parameter] && parameter.ParameterType.IsAssignableFrom(notification)).ToArray();
        var exact = candidates.FirstOrDefault(ctor => ctor.GetParameters()[0].ParameterType == notification);
        if (exact is not null) return callback => (TService)exact.Invoke([callback]);
        if (candidates.Length == 1) return callback => (TService)candidates[0].Invoke([callback]);
        if (candidates.Length > 1)
        {
            var names = string.Join(", ", candidates.Select(ctor => ctor.GetParameters()[0].ParameterType.FullName));
            throw new InvalidOperationException($"Ambiguous notification constructors for '{type.FullName}' implementing '{typeof(TService).FullName}': {names}. Use an explicit binder.");
        }

        var fallback = type.GetConstructor(Type.EmptyTypes) ??
            throw new InvalidOperationException($"No suitable public constructor for '{type.FullName}'. Expected a parameterless constructor or one accepting '{notification.FullName}'.");
        return _ => (TService)fallback.Invoke(null);
    }

    private Type Resolve(Type service)
    {
        var types = _candidates.Where(service.IsAssignableFrom).ToArray();
        if (types.Length == 1) return types[0];
        if (types.Length == 0)
            throw new InvalidOperationException($"No service implementation found for '{service.FullName}' in assembly '{_assembly.GetName().Name}'.");
        var names = string.Join(", ", types.Select(type => type.FullName));
        throw new InvalidOperationException($"Multiple service implementations found for '{service.FullName}': {names}. Use an explicit binder.");
    }
}
