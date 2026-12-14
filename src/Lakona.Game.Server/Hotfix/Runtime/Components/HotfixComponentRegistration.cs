using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Server.Hotfix;

// After initialization, root DI retains stable Types and empty one-shot factories.
// The initial assembly transfers to the normal generation owner, never a second provider.
internal sealed class HotfixComponentRegistration : IDisposable
{
    private readonly List<(Type Service, SingletonFactory Factory)> factories = [];
    private InitialGeneration? initial;
    private int initialized;

    internal sealed record InitialGeneration(HotfixAssemblySourceResult Source, HotfixAssemblyLoadContext Context,
        HotfixContractBinding Binding);

    internal string AssemblyPath => initial!.Source.AssemblyPath;

    internal static async ValueTask<HotfixComponentRegistration> PrepareAsync(
        IServiceCollection services, IConfiguration configuration, IReadOnlyList<string> roles,
        IHotfixAssemblySource source, IEnumerable<string> hostAssemblyNames,
        HotfixApplicationContract? application = null, ComponentStateRegistration? states = null)
    {
        var resolved = await source.ResolveAsync().ConfigureAwait(false);
        var context = new HotfixAssemblyLoadContext(resolved.AssemblyPath, hostAssemblyNames);
        try
        {
            var binding = new HotfixContractBinding(context.LoadMainAssemblyFromBytes(resolved.AssemblyPath),
                application, context, roles, states);
            var registration = Configure(services, binding, configuration);
            registration.initial = new InitialGeneration(resolved, context, binding);
            return registration;
        }
        catch { context.Unload(); throw; }
    }

    internal static HotfixComponentRegistration Configure(IServiceCollection services, HotfixContractBinding binding,
        IConfiguration configuration)
    {
        var original = services.ToHashSet();
        var registration = new HotfixComponentRegistration();
        try
        {
            foreach (var method in binding.Components.ConfigurationHooks)
                method.CreateDelegate<Action<IServiceCollection, IConfiguration>>()(services, configuration);
            if (original.Any(descriptor => ComponentStateRegistration.IsState(descriptor.ServiceType)
                && !services.Contains(descriptor)))
                throw new InvalidOperationException("ComponentConfigureServices cannot remove or replace framework-owned State registrations.");
            for (var index = 0; index < services.Count; index++)
            {
                var descriptor = services[index];
                if (original.Contains(descriptor)) continue;
                if (descriptor.IsKeyedService || descriptor.Lifetime != ServiceLifetime.Singleton
                    || !IsStableType(descriptor.ServiceType) || ComponentStateRegistration.IsState(descriptor.ServiceType)
                    || descriptor.ImplementationInstance is not null
                    || (descriptor.ImplementationType is { } implementation
                        && (!IsStableType(implementation) || ComponentStateRegistration.IsState(implementation))))
                    throw new InvalidOperationException($"ComponentConfigureServices registration '{descriptor.ServiceType}' must be an unkeyed singleton of closed stable types, using a type or factory, not an instance, component or State.");
                if (descriptor.ImplementationFactory is not { } factory) continue;
                var wrapper = new SingletonFactory(descriptor.ServiceType, factory);
                registration.factories.Add((descriptor.ServiceType, wrapper));
                services[index] = ServiceDescriptor.Singleton(descriptor.ServiceType, wrapper.Create);
            }
            return registration;
        }
        catch { registration.Dispose(); throw; }
    }

    internal void Initialize(IServiceProvider root)
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        try
        {
            // Include earlier descriptors hidden by last-registration semantics.
            // Their factories must also release the initial Hotfix generation.
            foreach (var service in factories.Select(item => item.Service).Distinct())
                _ = root.GetServices(service).ToArray();
        }
        finally { foreach (var (_, factory) in factories) factory.Clear(); }
    }

    internal InitialGeneration? TakeInitialGeneration() => Interlocked.Exchange(ref initial, null);

    public void Dispose()
    {
        foreach (var (_, factory) in factories) factory.Clear();
        TakeInitialGeneration()?.Context.Unload();
    }

    private static bool IsStableType(Type type) => !type.IsCollectible && !type.ContainsGenericParameters
        && !HotfixComponentCatalog.IsHotfixAssembly(type.Assembly) && !HotfixComponentCatalog.IsComponent(type)
        && (!type.HasElementType || IsStableType(type.GetElementType()!))
        && (!type.IsGenericType || type.GetGenericArguments().All(IsStableType));

    private sealed class SingletonFactory(Type service, Func<IServiceProvider, object> factory)
    {
        private Func<IServiceProvider, object>? pending = factory;

        internal object Create(IServiceProvider provider)
        {
            var activate = Interlocked.Exchange(ref pending, null)
                ?? throw new InvalidOperationException($"Component singleton '{service}' has a factory cycle or failed initialization. Restart the node.");
            var instance = activate(provider);
            if (instance is null || !IsStableType(instance.GetType()) || ComponentStateRegistration.IsState(instance.GetType())
                || instance is Delegate or Task or IServiceProvider)
            {
                // The rejected value has not transferred to DI ownership.
                if (instance is IAsyncDisposable asyncDisposable) asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                else (instance as IDisposable)?.Dispose();
                throw new InvalidOperationException($"Component singleton '{service}' must return a stable resource without Hotfix objects, delegates, tasks, providers or State.");
            }
            return instance;
        }

        internal void Clear() => Interlocked.Exchange(ref pending, null);
    }
}
