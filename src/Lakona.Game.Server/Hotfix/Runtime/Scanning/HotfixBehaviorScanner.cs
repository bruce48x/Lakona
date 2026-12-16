using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Http;
using Lakona.Rpc.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Lakona.Game.Server.Hotfix.Scanning;

public static class HotfixBehaviorScanner
{
    public static HotfixBehaviorScanResult Scan(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        return Scan(assemblies, includedTypes: null, requiredServiceContracts: null);
    }

    public static HotfixBehaviorScanResult Scan(
        Assembly assembly,
        IReadOnlyList<Type>? candidateTypes = null,
        IReadOnlyList<Type>? requiredServiceContracts = null)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        return Scan([assembly], candidateTypes, requiredServiceContracts);
    }

    private static HotfixBehaviorScanResult Scan(
        IReadOnlyList<Assembly> assemblies,
        IReadOnlyList<Type>? includedTypes,
        IReadOnlyList<Type>? requiredServiceContracts)
    {
        var manifests = new List<HotfixContractIndex>();
        var diagnostics = new List<string>();
        foreach (var assembly in assemblies.Distinct().OrderBy(a => a.FullName, StringComparer.Ordinal))
        {
            try
            {
                manifests.Add(HotfixContractIndex.Read(assembly));
            }
            catch (Exception exception) when (exception is InvalidOperationException or CustomAttributeFormatException
                or TypeLoadException or FileLoadException or FileNotFoundException or AmbiguousMatchException or ArgumentException)
            {
                diagnostics.Add($"Cannot read Hotfix manifest from '{assembly.FullName}': {exception.Message}");
            }
        }

        return diagnostics.Count == 0
            ? ConfigureStartup(Discover(manifests, includedTypes, requiredServiceContracts))
            : new HotfixBehaviorScanResult([], [], diagnostics);
    }

    // Binding only reads metadata. The host can validate the complete candidate and build
    // its stable root before any per-generation Startup configuration is executed.
    internal sealed record Binding(
        HotfixBehaviorScanResult Declarations,
        IReadOnlyList<(Type Type, MethodInfo? Actors, MethodInfo? Services)> StartupHooks)
    {
        internal HotfixBehaviorScanResult Activate() => RequireSuccess(ConfigureStartup(this));
    }

    internal static Binding Bind(
        HotfixContractIndex manifest, HotfixApplicationContract? application, HotfixAssemblyLoadContext? loadContext,
        IReadOnlyList<Type>? additionalContracts = null)
    {
        var binding = Discover([manifest], null, additionalContracts, loadContext, application);
        RequireSuccess(binding.Declarations);
        return binding;
    }

    private static HotfixBehaviorScanResult RequireSuccess(HotfixBehaviorScanResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        return result;
    }

    private static Binding Discover(
        IReadOnlyList<HotfixContractIndex> manifests,
        IReadOnlyList<Type>? includedTypes,
        IReadOnlyList<Type>? requiredServiceContracts,
        HotfixAssemblyLoadContext? loadContext = null,
        HotfixApplicationContract? application = null)
    {
        var methods = new List<HotfixMethodBinding>();
        var services = new List<HotfixServiceMethodBinding>();
        var lifecycles = new List<HotfixLifecycleBinding>();
        var httpEndpoints = new List<HotfixHttpEndpointMethodBinding>();
        var actorMethods = new List<HotfixActorMethodDescriptor>();
        var timerMethods = new List<HotfixTimerMethodDescriptor>();
        var actorLifecycles = new Dictionary<Type, ActorLifecycleMethods>();
        var diagnostics = new List<string>();
        var keys = new HashSet<HotfixMethodKey>();
        var actorMethodKeys = new HashSet<string>(StringComparer.Ordinal);
        var timerMethodKeys = new HashSet<string>(StringComparer.Ordinal);
        var serviceKeys = new HashSet<string>(StringComparer.Ordinal);
        var httpServiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serviceImplementations = new Dictionary<Type, HashSet<Type>>();
        var included = includedTypes is null ? null : new HashSet<Type>(includedTypes);
        var scanTypes = manifests.SelectMany(index => index.Modules
            .Where(type => included is null || included.Contains(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .Select(type => (Type: type, Index: index))).ToArray();
        var startupHooks = new List<(Type Type, MethodInfo? Actors, MethodInfo? Services)>();

        var startupConflicts = scanTypes.Select(item => item.Type)
            .Where(IsHotfixStartupType)
            .GroupBy(static type => type.Assembly)
            .Select(static group => new
            {
                Assembly = group.Key,
                Types = group.OrderBy(static type => type.FullName, StringComparer.Ordinal).ToArray()
            })
            .Where(static group => group.Types.Length > 1)
            .OrderBy(static group => group.Assembly.FullName, StringComparer.Ordinal)
            .ToArray();
        foreach (var conflict in startupConflicts)
        {
            var typeNames = string.Join(", ", conflict.Types.Select(static type => $"'{type.FullName}'"));
            diagnostics.Add(
                $"Hotfix assembly '{conflict.Assembly.FullName}' declares multiple [{GetAttributeName(typeof(HotfixStartupAttribute))}] composition roots; at most one is allowed: {typeNames}.");
        }

        foreach (var (type, index) in scanTypes)
        {
            using var scope = AssemblyLoadContext.EnterContextualReflection(type.Assembly);
            var behaviorActorType = type.GetCustomAttribute<HotfixBehaviorOfAttribute>()?.ActorType;
            if (behaviorActorType is not null)
            {
                if (type.IsAbstract || !type.IsSealed)
                {
                    diagnostics.Add($"Hotfix behavior '{type.FullName}' must be a sealed class.");
                    continue;
                }

                if (!ValidateServiceConstructors(type, diagnostics))
                {
                    continue;
                }

                ScanBehaviorType(
                    index, type,
                    behaviorActorType,
                    methods,
                    actorMethods,
                    actorLifecycles,
                    diagnostics,
                    keys,
                    actorMethodKeys);
                ScanActorTimerMethods(index, type, behaviorActorType, timerMethods, diagnostics, timerMethodKeys);
            }

            if (IsHotfixStartupType(type) && startupConflicts.Length == 0)
            {
                CollectStartupHooks(index, type, startupHooks, diagnostics);
            }

            if (TryGetHttpServiceName(type, diagnostics, out var httpServiceName))
            {
                if (!httpServiceNames.Add(httpServiceName))
                {
                    diagnostics.Add(
                        $"Application HTTP service name '{httpServiceName}' is declared by more than one Hotfix class.");
                }
                else
                {
                    ScanHttpServiceType(
                        index, type,
                        httpServiceName,
                        httpEndpoints,
                        diagnostics);
                }
            }

            foreach (var serviceBinding in GetHotfixServiceContracts(index, type, diagnostics))
            {
                var serviceContract = serviceBinding.ContractType;
                if (application is not null)
                {
                    if (serviceBinding.Kind == HotfixServiceBindingKind.Service &&
                        !application.RequiredServices.ContainsKey(serviceContract) && serviceContract.IsDefined(typeof(RpcServiceAttribute)))
                    {
                        diagnostics.Add($"Hotfix service '{serviceContract}' is not declared by ServerApp. Check the ServerApp project reference and LakonaProjectRole=Shared in the contract project.");
                        continue;
                    }
                    if (serviceBinding.Kind == HotfixServiceBindingKind.Lifecycle && application.RequiredServices.ContainsKey(serviceContract))
                    {
                        diagnostics.Add($"ServerApp RPC contract '{serviceContract}' requires [HotfixService].");
                        continue;
                    }
                }
                if (!serviceImplementations.TryGetValue(serviceContract, out var implementations))
                {
                    implementations = [];
                    serviceImplementations.Add(serviceContract, implementations);
                }

                implementations.Add(type);
                ScanServiceType(index, type, serviceBinding, services, lifecycles, diagnostics, serviceKeys);
            }
        }

        if (application is not null)
        {
            foreach (var binding in services)
            {
                if (application.RequiredServices.TryGetValue(binding.ContractType, out var expected) &&
                    (binding.ParameterTypes[0] is not { IsGenericType: true } actual ||
                     actual.GetGenericTypeDefinition() != expected))
                    diagnostics.Add($"Hotfix service '{binding.ContractType}' must accept the ServerApp call type '{expected}'.");
            }
        }

        foreach (var contract in (requiredServiceContracts ?? Array.Empty<Type>())
                     .Union(application?.RequiredServices.Keys ?? [])
                     .OrderBy(static contract => contract.FullName, StringComparer.Ordinal))
        {
            serviceImplementations.TryGetValue(contract, out var implementations);
            var count = implementations?.Count ?? 0;
            if (count != 1)
            {
                diagnostics.Add($"Hotfix service contract '{contract.FullName}' requires exactly one [HotfixService] or [HotfixLifecycle] implementation; found {count}.");
            }
        }

        if (diagnostics.Count == 0 && loadContext is not null)
            diagnostics.AddRange(HotfixDispatchBoundaryValidator.Validate(loadContext, methods, services, timerMethods, lifecycles, actorLifecycles.Keys));

        var declarations = new HotfixBehaviorScanResult(
            methods,
            services,
            actorMethods,
            [],
            [],
            actorLifecycles
                .OrderBy(static item => item.Key.FullName, StringComparer.Ordinal)
                .Select(static item => item.Value.ToDescriptor(item.Key))
                .ToArray(),
            timerMethods,
            [],
            diagnostics)
        {
            Lifecycles = lifecycles,
            HttpEndpoints = httpEndpoints
                .OrderBy(static endpoint => endpoint.Endpoint.Service, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static endpoint => endpoint.Endpoint.Method, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static endpoint => endpoint.Endpoint.RoutePattern, StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
        return new Binding(declarations, startupHooks);
    }

    private static HotfixBehaviorScanResult ConfigureStartup(Binding binding)
    {
        if (!binding.Declarations.Succeeded || binding.StartupHooks.Count == 0)
            return binding.Declarations;

        var actorStartups = new List<ActorStartupDeclaration>();
        var actorPlacements = new List<ActorPlacementDeclaration>();
        var startupServices = new List<ServiceDescriptor>();
        var diagnostics = new List<string>();
        var startupActors = new HashSet<Type>();
        var invalidStartupActors = new HashSet<Type>();
        var placementActors = new HashSet<Type>();
        foreach (var hooks in binding.StartupHooks)
            InvokeStartupHooks(hooks.Type, hooks.Actors, hooks.Services, actorStartups, actorPlacements,
                startupServices, diagnostics, startupActors, invalidStartupActors, placementActors);

        return binding.Declarations with
        {
            ActorStartups = actorStartups,
            ActorPlacements = actorPlacements,
            StartupServices = startupServices,
            Diagnostics = diagnostics
        };
    }

    private static bool TryGetHttpServiceName(
        Type type,
        List<string> diagnostics,
        out string serviceName)
    {
        var attribute = type.GetCustomAttribute<LakonaHttpServiceAttribute>();
        if (attribute is null)
        {
            serviceName = "";
            return false;
        }

        if (string.IsNullOrWhiteSpace(attribute.Name))
        {
            diagnostics.Add(
                $"Application HTTP service '{type.FullName}' must declare a non-empty service name.");
            serviceName = "";
            return false;
        }

        serviceName = attribute.Name;
        return true;
    }

    private static void ScanHttpServiceType(
        HotfixContractIndex index, Type serviceType,
        string serviceName,
        List<HotfixHttpEndpointMethodBinding> endpoints,
        List<string> diagnostics)
    {
        if (!serviceType.IsVisible
            || serviceType.IsAbstract
            || !serviceType.IsSealed
            || serviceType.ContainsGenericParameters)
        {
            diagnostics.Add(
                $"Application HTTP service '{serviceType.FullName}' must be a public sealed non-generic concrete class.");
            return;
        }

        if (!ValidateServiceConstructors(serviceType, diagnostics))
        {
            return;
        }

        var routeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var methods = index.Methods(serviceType, HotfixEntryKind.Http);
        var handlerCount = 0;
        foreach (var method in methods)
        {
            var attribute = method.GetCustomAttribute<LakonaHttpEndpointAttribute>()!;
            var httpMethod = attribute.Method;
            var routePattern = attribute.RoutePattern;
            if (!method.IsPublic
                || method.IsSpecialName
                || method.IsStatic
                || method.IsGenericMethod
                || method.ContainsGenericParameters
                || string.IsNullOrWhiteSpace(httpMethod)
                || httpMethod.Any(char.IsWhiteSpace)
                || string.IsNullOrWhiteSpace(routePattern)
                || !routePattern.StartsWith("/", StringComparison.Ordinal)
                || method.GetParameters() is not [{ ParameterType: var parameterType }]
                || parameterType != typeof(LakonaHttpCall)
                || method.ReturnType != typeof(ValueTask<LakonaHttpResponse>))
            {
                diagnostics.Add(
                    $"Application HTTP method '{serviceType.FullName}.{method.Name}' must be a public instance non-generic method with one LakonaHttpCall parameter, an exact ValueTask<LakonaHttpResponse> return type, and one valid [LakonaHttpEndpoint(method, route)].");
                continue;
            }

            if (IsManagementRoute(routePattern))
            {
                diagnostics.Add(
                    $"Application HTTP method '{serviceType.FullName}.{method.Name}' cannot expose reserved Management route '{routePattern}'.");
                continue;
            }

            var normalizedMethod = httpMethod.ToUpperInvariant();
            var routeKey = normalizedMethod + "\n" + routePattern;
            if (!routeKeys.Add(routeKey))
            {
                diagnostics.Add(
                    $"Application HTTP service '{serviceName}' contains duplicate route '{normalizedMethod} {routePattern}'.");
                continue;
            }

            endpoints.Add(new HotfixHttpEndpointMethodBinding(
                new HotfixHttpEndpointDescriptor(serviceName, normalizedMethod, routePattern),
                method,
                serviceType,
                method.GetParameters()[0].ParameterType,
                method.ReturnType.GetGenericArguments()[0]));
            handlerCount++;
        }

        if (handlerCount == 0)
        {
            diagnostics.Add(
                $"Application HTTP service '{serviceType.FullName}' must declare at least one valid endpoint.");
        }
    }

    private static bool IsManagementRoute(string routePattern)
    {
        return routePattern.Equals("/_lakona", StringComparison.OrdinalIgnoreCase)
            || routePattern.StartsWith("/_lakona/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHotfixStartupType(Type type) => type.IsDefined(typeof(HotfixStartupAttribute), false);

    private static void CollectStartupHooks(
        HotfixContractIndex index, Type startupType,
        List<(Type, MethodInfo?, MethodInfo?)> hooks, List<string> diagnostics)
    {
        if (!startupType.IsVisible || !startupType.IsAbstract || !startupType.IsSealed || startupType.ContainsGenericParameters)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' must be a public static class without generic parameters, including on containing types.");
            return;
        }

        var diagnosticCount = diagnostics.Count;
        var actorsMethod = ResolveHotfixStartupMethod(
            index, HotfixEntryKind.ConfigureActors, startupType,
            typeof(HotfixConfigureActorsAttribute),
            typeof(ActorHostBuilder),
            diagnostics);
        var servicesMethod = ResolveHotfixStartupMethod(
            index, HotfixEntryKind.ConfigureServices, startupType,
            typeof(HotfixConfigureServicesAttribute),
            typeof(IServiceCollection),
            diagnostics);
        if (diagnostics.Count == diagnosticCount) hooks.Add((startupType, actorsMethod, servicesMethod));
    }

    private static void InvokeStartupHooks(
        Type startupType, MethodInfo? actorsMethod, MethodInfo? servicesMethod,
        List<ActorStartupDeclaration> actorStartups,
        List<ActorPlacementDeclaration> actorPlacements,
        List<ServiceDescriptor> startupServices,
        List<string> diagnostics,
        HashSet<Type> startupActors,
        HashSet<Type> invalidStartupActors,
        HashSet<Type> placementActors)
    {
        if (actorsMethod is not null)
        {
            var builder = new ActorHostBuilder();
            if (TryInvokeHotfixStartupMethod(startupType, actorsMethod, builder, diagnostics))
            {
                foreach (var startup in builder.Startups)
                {
                    var actorType = startup.ActorType;
                    if (!startupActors.Add(actorType))
                    {
                        invalidStartupActors.Add(actorType);
                        actorStartups.RemoveAll(item => item.ActorType == actorType);
                        diagnostics.Add($"Duplicate actor startup for '{actorType.FullName}'.");
                        continue;
                    }

                    if (!invalidStartupActors.Contains(actorType))
                    {
                        actorStartups.Add(startup);
                    }
                }

                foreach (var placement in builder.Placements)
                {
                    if (!placementActors.Add(placement.ActorType))
                    {
                        diagnostics.Add($"Duplicate actor placement for '{placement.ActorType.FullName}'.");
                        continue;
                    }

                    actorPlacements.Add(placement);
                }
            }
        }

        if (servicesMethod is not null)
        {
            var services = new ServiceCollection();
            if (TryInvokeHotfixStartupMethod(startupType, servicesMethod, services, diagnostics))
            {
                startupServices.AddRange(services);
            }
        }
    }

    private static MethodInfo? ResolveHotfixStartupMethod(
        HotfixContractIndex index, HotfixEntryKind kind, Type startupType,
        Type attributeType,
        Type parameterType,
        List<string> diagnostics)
    {
        var methods = index.Methods(startupType, kind);

        if (methods.Count == 0)
        {
            return null;
        }

        if (methods.Count != 1)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' must declare at most one [{GetAttributeName(attributeType)}] public static void method with one {parameterType.Name} parameter.");
            return null;
        }

        var method = methods[0];
        var parameters = method.GetParameters();
        if (!method.IsPublic ||
            !method.IsStatic ||
            method.IsGenericMethod ||
            method.IsDefined(typeof(System.Runtime.CompilerServices.AsyncStateMachineAttribute), false) ||
            (method.IsDefined(typeof(HotfixConfigureActorsAttribute), false) &&
                method.IsDefined(typeof(HotfixConfigureServicesAttribute), false)) ||
            method.ReturnType != typeof(void) ||
            parameters.Length != 1 ||
            parameters[0].ParameterType != parameterType)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' method marked [{GetAttributeName(attributeType)}] must be public static void with one by-value {parameterType.Name} parameter, non-generic and synchronous, with only one configuration attribute.");
            return null;
        }

        return method;
    }

    private static string GetAttributeName(Type attributeType)
    {
        return attributeType.Name.EndsWith("Attribute", StringComparison.Ordinal)
            ? attributeType.Name[..^"Attribute".Length]
            : attributeType.Name;
    }

    private static bool TryInvokeHotfixStartupMethod(
        Type startupType,
        MethodInfo method,
        object argument,
        List<string> diagnostics)
    {
        try
        {
            method.Invoke(null, [argument]);
            return true;
        }
        catch (TargetInvocationException ex)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' {method.Name} failed: {ex.InnerException?.Message ?? ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' {method.Name} failed: {ex.Message}");
            return false;
        }
    }

    private static IReadOnlyList<HotfixServiceBindingDescriptor> GetHotfixServiceContracts(
        HotfixContractIndex index, Type type,
        List<string> diagnostics)
    {
        var service = type.GetCustomAttribute<HotfixServiceAttribute>();
        var lifecycle = type.GetCustomAttribute<HotfixLifecycleAttribute>();

        if (service is not null && lifecycle is not null)
        {
            diagnostics.Add($"Hotfix type '{type.FullName}' must not use both [HotfixService] and [HotfixLifecycle].");
            return [];
        }

        if (service is not null)
            return [new HotfixServiceBindingDescriptor(service.ContractType, HotfixServiceBindingKind.Service)];
        if (lifecycle is null) return [];
        var contracts = index.LifecycleContracts(type)
            .OrderBy(contract => contract.FullName, StringComparer.Ordinal)
            .Select(contract => new HotfixServiceBindingDescriptor(contract, HotfixServiceBindingKind.Lifecycle))
            .ToArray();
        if (contracts.Length == 0)
            diagnostics.Add($"Hotfix lifecycle '{type.FullName}' must implement a lifecycle interface with methods accepting HotfixLifecycleCall<TRequest>.");
        return contracts;
    }

    private static IEnumerable<MethodInfo> LifecycleContractMethods(Type contract) =>
        contract.GetInterfaces().Append(contract).SelectMany(type => type.GetMethods()).Distinct();

    private static bool IsLifecycleCall(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HotfixLifecycleCall<>);

    private static void ScanBehaviorType(
        HotfixContractIndex index, Type behaviorType,
        Type stateType,
        List<HotfixMethodBinding> methods,
        List<HotfixActorMethodDescriptor> actorMethods,
        Dictionary<Type, ActorLifecycleMethods> actorLifecycles,
        List<string> diagnostics,
        HashSet<HotfixMethodKey> keys,
        HashSet<string> actorMethodKeys)
    {
        if (!typeof(Actors.Actor).IsAssignableFrom(stateType))
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' must target a Lakona actor.");
            return;
        }

        ScanActorLifecycleMethods(index, behaviorType, stateType, actorLifecycles, diagnostics);
        foreach (var method in index.Methods(behaviorType, HotfixEntryKind.Actor))
        {
            var parameters = method.GetParameters();
            if (parameters.Length == 0 || parameters[0].ParameterType != stateType)
            {
                diagnostics.Add($"Hotfix method '{behaviorType.FullName}.{method.Name}' must start with '{stateType.FullName} self'.");
                continue;
            }

            if (method.ContainsGenericParameters)
            {
                diagnostics.Add($"Hotfix method '{behaviorType.FullName}.{method.Name}' must not be generic.");
                continue;
            }

            if (method.ReturnType.ContainsGenericParameters
                || parameters.Any(static parameter => parameter.ParameterType.ContainsGenericParameters))
            {
                diagnostics.Add($"Hotfix method '{behaviorType.FullName}.{method.Name}' must not use open generic return or parameter types.");
                continue;
            }

            if (parameters.Any(static parameter => parameter.IsOut || parameter.ParameterType.IsByRef || parameter.ParameterType.IsPointer))
            {
                diagnostics.Add($"Hotfix method '{behaviorType.FullName}.{method.Name}' must not use by-ref, out, or pointer parameter types.");
                continue;
            }

            var argumentTypes = parameters.Skip(1).Select(static parameter => parameter.ParameterType).ToArray();
            var key = new HotfixMethodKey(
                stateType.FullName ?? stateType.Name,
                method.Name,
                method.ReturnType.FullName ?? method.ReturnType.Name,
                argumentTypes.Select(static type => type.FullName ?? type.Name).ToArray());

            if (!keys.Add(key))
            {
                diagnostics.Add($"Duplicate hotfix method key '{key}'.");
                continue;
            }

            methods.Add(new HotfixMethodBinding(key, method, behaviorType, stateType, method.ReturnType, argumentTypes));

            ScanActorApiMethod(index.Entry(method), behaviorType, stateType, method, actorMethods, diagnostics, actorMethodKeys);
        }
    }

    private static void ScanActorLifecycleMethods(
        HotfixContractIndex index, Type behaviorType,
        Type actorType,
        Dictionary<Type, ActorLifecycleMethods> actorLifecycles,
        List<string> diagnostics)
    {
        var candidates = index.Methods(behaviorType, HotfixEntryKind.ActorStart)
            .Concat(index.Methods(behaviorType, HotfixEntryKind.ActorStop));
        foreach (var method in candidates)
        {
            var isStart = method.IsDefined(typeof(ActorStartAttribute), inherit: false);
            var isStop = method.IsDefined(typeof(ActorStopAttribute), inherit: false);
            if (isStart && isStop)
            {
                diagnostics.Add($"Hotfix actor lifecycle method '{behaviorType.FullName}.{method.Name}' must not use both [ActorStart] and [ActorStop].");
                continue;
            }

            var expectedCallType = isStart ? typeof(ActorStartCall) : typeof(ActorStopCall);
            if (!IsValidActorLifecycleMethod(method, actorType, expectedCallType))
            {
                diagnostics.Add($"Hotfix actor lifecycle method '{behaviorType.FullName}.{method.Name}' must be public instance ValueTask with parameters ({actorType.FullName} actor, {expectedCallType.Name} call).");
                continue;
            }

            if (isStart && method.GetParameters()[1].ParameterType.IsGenericType)
            {
                try
                {
                    Lakona.Game.Server.Actors.ActorStartArguments.ValidateType(method.GetParameters()[1].ParameterType.GenericTypeArguments[0]);
                }
                catch (InvalidOperationException exception)
                {
                    diagnostics.Add($"Invalid ActorStart arguments for '{behaviorType.FullName}.{method.Name}': {exception.Message}");
                    continue;
                }
            }

            if (!actorLifecycles.TryGetValue(actorType, out var lifecycle))
            {
                lifecycle = new ActorLifecycleMethods(behaviorType);
                actorLifecycles.Add(actorType, lifecycle);
            }

            if (isStart)
            {
                if (lifecycle.StartMethod is not null)
                {
                    diagnostics.Add($"Duplicate [ActorStart] method for actor '{actorType.FullName}'.");
                    continue;
                }

                lifecycle.StartMethod = method;
                continue;
            }

            if (lifecycle.StopMethod is not null)
            {
                diagnostics.Add($"Duplicate [ActorStop] method for actor '{actorType.FullName}'.");
                continue;
            }

            lifecycle.StopMethod = method;
        }
    }

    private static bool IsValidActorLifecycleMethod(
        MethodInfo method,
        Type actorType,
        Type callType)
    {
        var parameters = method.GetParameters();
        return !method.IsStatic &&
            !method.IsGenericMethod &&
            method.ReturnType == typeof(ValueTask) &&
            parameters.Length == 2 &&
            parameters[0].ParameterType == actorType &&
            (parameters[1].ParameterType == callType ||
             (callType == typeof(ActorStartCall) && parameters[1].ParameterType.IsGenericType &&
              parameters[1].ParameterType.GetGenericTypeDefinition() == typeof(ActorStartCall<>)));
    }

    private static void ScanActorApiMethod(
        HotfixEntryAttribute entry, Type behaviorType,
        Type actorType,
        MethodInfo method,
        List<HotfixActorMethodDescriptor> actorMethods,
        List<string> diagnostics,
        HashSet<string> actorMethodKeys)
    {
        var parameters = method.GetParameters();
        if (parameters.Length != 2 ||
            parameters[0].ParameterType != actorType ||
            parameters[1].ParameterType == typeof(CancellationToken) ||
            parameters[1].ParameterType.ContainsGenericParameters)
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' actor API method '{method.Name}' must use '{actorType.FullName} self, Request request (no CancellationToken)'.");
            return;
        }

        if (method.ReturnType != typeof(ValueTask) && !IsValueTaskResult(method.ReturnType))
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' actor API method '{method.Name}' must return ValueTask or ValueTask<TResult>.");
            return;
        }

        var requestType = parameters[1].ParameterType;
        if (ContainsTypeFromAssembly(requestType, behaviorType.Assembly))
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' actor API method '{method.Name}' uses request type '{requestType.FullName ?? requestType.Name}' from the hotfix assembly; request DTOs must live outside hotfix code.");
            return;
        }

        var resultType = method.ReturnType == typeof(ValueTask)
            ? null
            : method.ReturnType.GetGenericArguments()[0];
        if (resultType is not null && ContainsTypeFromAssembly(resultType, behaviorType.Assembly))
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' actor API method '{method.Name}' uses result type '{resultType.FullName ?? resultType.Name}' from the hotfix assembly; result DTOs must live outside hotfix code.");
            return;
        }

        var wireName = entry.WireName!;
        var methodKey = entry.ActorKey!;

        if (!actorMethodKeys.Add(methodKey))
        {
            diagnostics.Add($"Hotfix behavior '{behaviorType.FullName}' duplicate canonical actor API method key '{methodKey}' for method '{method.Name}'.");
            return;
        }

        actorMethods.Add(new HotfixActorMethodDescriptor(
            methodKey,
            behaviorType,
            actorType,
            wireName,
            requestType,
            resultType,
            method, entry.ActorId));
    }

    private static void ScanActorTimerMethods(HotfixContractIndex index, Type behaviorType, Type actorType,
        List<HotfixTimerMethodDescriptor> timerMethods, List<string> diagnostics, HashSet<string> keys)
    {
        foreach (var method in index.Methods(behaviorType, HotfixEntryKind.Timer))
        {
            var parameters = method.GetParameters();
            if (!typeof(Lakona.Game.Server.Actors.Actor).IsAssignableFrom(actorType)
                || method.IsStatic || method.IsGenericMethod || method.ReturnType != typeof(ValueTask)
                || parameters.Length != 2 || parameters[0].ParameterType != actorType
                || (parameters[1].ParameterType != typeof(TimerTick)
                    && (!parameters[1].ParameterType.IsGenericType
                        || parameters[1].ParameterType.GetGenericTypeDefinition() != typeof(TimerTick<>)))
                || method.IsDefined(typeof(Lakona.Game.Server.Actors.ActorMethodAttribute), false)
                || method.IsDefined(typeof(Lakona.Game.Server.Actors.ActorIgnoreAttribute), false)
                || method.IsDefined(typeof(ActorStartAttribute), false) || method.IsDefined(typeof(ActorStopAttribute), false))
            {
                diagnostics.Add($"Actor timer '{behaviorType.FullName}.{method.Name}' must be an instance non-generic ValueTask method with ({actorType.Name}, TimerTick<TArgs> or TimerTick) and only [ActorTimer].");
                continue;
            }
            var argsType = parameters[1].ParameterType == typeof(TimerTick)
                ? typeof(void) : parameters[1].ParameterType.GetGenericArguments()[0];
            var key = CreateTimerMethodKey(behaviorType, method.Name, argsType);
            if (!keys.Add(key))
            {
                diagnostics.Add($"Duplicate actor timer method key '{key}'.");
                continue;
            }
            timerMethods.Add(new HotfixTimerMethodDescriptor(key, behaviorType, argsType, method, actorType));
        }
    }

    private static string CreateTimerMethodKey(Type callbackType, string methodName, Type argsType)
    {
        return $"timer:{HotfixActorApiMetadata.CreateTypeIdentity(callbackType)}|method:{methodName}|args:{HotfixActorApiMetadata.CreateTypeIdentity(argsType)}";
    }

    private static bool ContainsTypeFromAssembly(Type type, Assembly assembly)
    {
        if (type.Assembly == assembly)
        {
            return true;
        }

        if (type.HasElementType && type.GetElementType() is { } elementType)
        {
            return ContainsTypeFromAssembly(elementType, assembly);
        }

        return type.IsGenericType &&
            type.GetGenericArguments().Any(argument => ContainsTypeFromAssembly(argument, assembly));
    }

    private static void ScanServiceType(
        HotfixContractIndex manifest, Type serviceType,
        HotfixServiceBindingDescriptor binding,
        List<HotfixServiceMethodBinding> services,
        List<HotfixLifecycleBinding> lifecycles,
        List<string> diagnostics,
        HashSet<string> serviceKeys)
    {
        var contractType = binding.ContractType;
        if (serviceType.IsAbstract || serviceType.IsInterface || !serviceType.IsSealed)
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' must be a sealed concrete class.");
            return;
        }

        if (serviceType.ContainsGenericParameters)
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' must not be an open generic type.");
            return;
        }

        if (!ValidateServiceConstructors(serviceType, diagnostics))
        {
            return;
        }

        if (binding.Kind == HotfixServiceBindingKind.Lifecycle)
        {
            ScanLifecycleContract(serviceType, contractType, lifecycles, diagnostics);
            return;
        }

        var implementedMethodIds = new HashSet<int>();
        var byId = new Dictionary<int, MethodInfo>();
        foreach (var member in contractType.GetMethods())
        {
            if (member.GetCustomAttribute<RpcMethodAttribute>() is { MethodId: var id } && !byId.TryAdd(id, member))
                diagnostics.Add($"Duplicate stable RPC method id {id} on '{contractType.FullName}'.");
        }
        foreach (var method in manifest.Methods(serviceType, HotfixEntryKind.Rpc))
        {
            if (method.ContainsGenericParameters)
            {
                diagnostics.Add($"Hotfix service method '{serviceType.FullName}.{method.Name}' must not be generic.");
                continue;
            }

            var parameters = method.GetParameters();
            if (parameters.Length != 1)
            {
                diagnostics.Add($"Hotfix service method '{serviceType.FullName}.{method.Name}' must have exactly one argument.");
                continue;
            }

            if (method.ReturnType != typeof(ValueTask) && !IsValueTaskResult(method.ReturnType))
            {
                diagnostics.Add($"Hotfix service method '{serviceType.FullName}.{method.Name}' must return ValueTask or ValueTask<TResult>.");
                continue;
            }

            var returnType = method.ReturnType == typeof(ValueTask)
                ? typeof(ValueTask)
                : method.ReturnType.GetGenericArguments()[0];
            var callType = parameters[0].ParameterType;
            if (!TryGetServiceCallRequestType(callType, out var requestType))
            {
                diagnostics.Add($"Hotfix service method '{serviceType.FullName}.{method.Name}' must use a generated service call context implementing IHotfixServiceCall<TRequest>.");
                continue;
            }

            var methodId = manifest.Entry(method).RpcMethodId;
            // The loaded stable contract can have changed since compilation.
            if (!byId.TryGetValue(methodId, out var contractMethod) || contractMethod.Name != method.Name ||
                contractMethod.GetParameters() is not [{ ParameterType: var expected }] || expected != requestType)
            {
                diagnostics.Add($"Hotfix manifest method '{serviceType.FullName}.{method.Name}' does not match '{contractType.FullName}' RPC method id {methodId} with request '{requestType}'.");
                continue;
            }

            if (method.ReturnType != contractMethod.ReturnType)
            {
                diagnostics.Add(
                    $"Hotfix service method '{serviceType.FullName}.{method.Name}' must return '{contractMethod.ReturnType}' to match contract method '{contractType.FullName}.{contractMethod.Name}', but returns '{method.ReturnType}'.");
                continue;
            }

            Type[] parameterTypes = [callType];
            var key = HotfixDispatch.CreateServiceKey(contractType, methodId, returnType, parameterTypes);
            if (!implementedMethodIds.Add(methodId) || !serviceKeys.Add(key))
            {
                diagnostics.Add($"Duplicate hotfix service method key '{key}'.");
                continue;
            }

            services.Add(new HotfixServiceMethodBinding(key, methodId, method, serviceType, contractType, returnType, parameterTypes));
        }

        foreach (var (methodId, contractMethod) in byId)
        {
            if (implementedMethodIds.Contains(methodId)) continue;
            diagnostics.Add(
                $"Hotfix service '{serviceType.FullName}' does not implement required contract method '{contractType.FullName}.{contractMethod.Name}' with stable method id {methodId}.");
        }
    }

    private static void ScanLifecycleContract(Type implementation, Type contract,
        List<HotfixLifecycleBinding> lifecycles, List<string> diagnostics)
    {
        var valid = true;
        foreach (var method in LifecycleContractMethods(contract))
        {
            var parameters = method.GetParameters();
            if (method.IsStatic || method.ContainsGenericParameters || parameters.Length != 1 ||
                !IsLifecycleCall(parameters[0].ParameterType) ||
                (method.ReturnType != typeof(ValueTask) && !IsValueTaskResult(method.ReturnType)))
            {
                diagnostics.Add($"Hotfix lifecycle '{implementation.FullName}' contract method '{method.DeclaringType?.FullName}.{method.Name}' must be an instance non-generic method accepting HotfixLifecycleCall<TRequest> and returning ValueTask or ValueTask<TResult>.");
                valid = false;
            }
        }
        if (!valid) return;
        if (contract != typeof(IGameSessionLifecycle) && lifecycles.Any(binding => binding.ContractType == contract))
            diagnostics.Add($"Duplicate hotfix lifecycle implementation for contract '{contract.FullName}'.");
        else
            lifecycles.Add(new HotfixLifecycleBinding(contract, implementation));
    }

    private static bool ValidateServiceConstructors(Type serviceType, List<string> diagnostics)
    {
        var publicConstructors = serviceType.GetConstructors();
        if (publicConstructors.Length == 0)
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' must have a public constructor for instance dispatch.");
            return false;
        }

        var markedConstructors = publicConstructors
            .Where(static constructor => constructor.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), inherit: false))
            .ToArray();
        if (markedConstructors.Length > 1)
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' must not mark more than one public constructor with [ActivatorUtilitiesConstructor].");
            return false;
        }

        if (markedConstructors.Length == 0 && publicConstructors.Length > 1)
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' has multiple public constructors; mark the intended constructor with [ActivatorUtilitiesConstructor].");
            return false;
        }

        return true;
    }

    private static bool IsValueTaskResult(Type type)
    {
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>);
    }

    private static bool TryGetServiceCallRequestType(Type parameterType, out Type requestType)
    {
        if (parameterType.IsGenericType &&
            parameterType.GetGenericTypeDefinition() == typeof(IHotfixServiceCall<>))
        {
            requestType = parameterType.GetGenericArguments()[0];
            return true;
        }

        var serviceCallInterfaces = parameterType
            .GetInterfaces()
            .Where(static candidate =>
                candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(IHotfixServiceCall<>))
            .ToArray();
        if (serviceCallInterfaces.Length == 1)
        {
            requestType = serviceCallInterfaces[0].GetGenericArguments()[0];
            return true;
        }

        requestType = null!;
        return false;
    }

    private sealed record HotfixServiceBindingDescriptor(
        Type ContractType,
        HotfixServiceBindingKind Kind);

    private sealed class ActorLifecycleMethods(Type behaviorType)
    {
        public Type BehaviorType { get; } = behaviorType;

        public MethodInfo? StartMethod { get; set; }

        public MethodInfo? StopMethod { get; set; }

        public HotfixActorLifecycleDescriptor ToDescriptor(Type actorType)
        {
            return new HotfixActorLifecycleDescriptor(BehaviorType, actorType, StartMethod, StopMethod);
        }
    }

    private enum HotfixServiceBindingKind
    {
        Service,
        Lifecycle
    }
}
