using System.Reflection;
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
    private readonly List<SingletonFactory> factories = [];
    private readonly List<Type> activationTypes = [];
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
                registration.factories.Add(wrapper);
                services[index] = ServiceDescriptor.Singleton(descriptor.ServiceType, wrapper.Create);
            }
            registration.PlanActivation(services);
            return registration;
        }
        catch { registration.Dispose(); throw; }
    }

    // DI can address the last descriptor directly. Only use collection resolution
    // when earlier factories really require it and it cannot activate App services.
    private void PlanActivation(IServiceCollection services)
    {
        foreach (var group in factories.GroupBy(factory => factory.Service))
        {
            var service = group.Key;
            var descriptors = services.Where(d => !d.IsKeyedService && d.ServiceType == service);
            if (group.Count() == 1 && ReferenceEquals(descriptors.Last().ImplementationFactory?.Target, group.First()))
            {
                activationTypes.Add(service);
                continue;
            }

            var collection = typeof(IEnumerable<>).MakeGenericType(service);
            if (descriptors.Any(d => d.ImplementationInstance is null && d.ImplementationFactory?.Target is not SingletonFactory)
                || services.Any(d => !d.IsKeyedService && (d.ServiceType == collection || d.ServiceType == typeof(IEnumerable<>)
                    || (service.IsConstructedGenericType && d.ServiceType == service.GetGenericTypeDefinition()))))
                throw new InvalidOperationException($"Component singleton factories for '{service}' are hidden. Resolving IEnumerable<{service}> must reach all of them without constructing unrelated services. Register distinct service types or move composition to App AddServices.");
            activationTypes.Add(collection);
        }
    }

    internal void Initialize(IServiceProvider root)
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        try
        {
            foreach (var type in activationTypes) _ = root.GetRequiredService(type);
            foreach (var factory in factories)
                if (!factory.Created)
                    throw new InvalidOperationException($"Root DI did not activate the component singleton factory for '{factory.Service}'. Check for registrations shadowing it.");
        }
        finally { foreach (var factory in factories) factory.Clear(); }
    }

    internal InitialGeneration? TakeInitialGeneration() => Interlocked.Exchange(ref initial, null);

    public void Dispose()
    {
        foreach (var factory in factories) factory.Clear();
        TakeInitialGeneration()?.Context.Unload();
    }

    private static bool IsStableType(Type type) => !type.IsCollectible && !type.ContainsGenericParameters
        && !HotfixComponentCatalog.IsHotfixAssembly(type.Assembly) && !HotfixComponentCatalog.IsComponent(type)
        && (!type.HasElementType || IsStableType(type.GetElementType()!))
        && (!type.IsGenericType || type.GetGenericArguments().All(IsStableType));

    private static bool IsHotfixMetadata(object? instance) => instance switch
    {
        Assembly assembly => assembly.IsCollectible || HotfixComponentCatalog.IsHotfixAssembly(assembly),
        Module module => IsHotfixMetadata(module.Assembly),
        Type type when type.IsConstructedGenericType => type.GetGenericArguments().Any(IsHotfixMetadata)
            || IsHotfixMetadata(type.Assembly),
        MethodInfo method when method.IsConstructedGenericMethod => method.GetGenericArguments().Any(IsHotfixMetadata)
            || IsHotfixMetadata(method.GetGenericMethodDefinition()),
        MemberInfo member => member.IsCollectible || IsHotfixMetadata(member.Module),
        ParameterInfo parameter => IsHotfixMetadata(parameter.Member),
        _ => false
    };

    private sealed class SingletonFactory(Type service, Func<IServiceProvider, object> factory)
    {
        private Func<IServiceProvider, object>? pending = factory;
        internal Type Service { get; } = service;
        internal bool Created { get; private set; }

        internal object Create(IServiceProvider provider)
        {
            var activate = Interlocked.Exchange(ref pending, null)
                ?? throw new InvalidOperationException($"Component singleton '{Service}' has a factory cycle or failed initialization. Restart the node.");
            var instance = activate(provider);
            if (instance is null || !IsStableType(instance.GetType()) || ComponentStateRegistration.IsState(instance.GetType())
                || instance is Delegate or Task or IServiceProvider || IsHotfixMetadata(instance))
            {
                var invalid = new InvalidOperationException($"Component singleton '{Service}' must return a stable resource without Hotfix objects, metadata, delegates, tasks, providers or State.");
                // The injected provider belongs to the host. Other factory results
                // must be fresh resources ready for transfer to DI.
                if (!ReferenceEquals(instance, provider))
                {
                    try
                    {
                        if (instance is IAsyncDisposable asyncDisposable) asyncDisposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        else (instance as IDisposable)?.Dispose();
                    }
                    catch (Exception cleanup) { throw new AggregateException(invalid, cleanup); }
                }
                throw invalid;
            }
            Created = true;
            return instance;
        }

        internal void Clear() => Interlocked.Exchange(ref pending, null);
    }
}
