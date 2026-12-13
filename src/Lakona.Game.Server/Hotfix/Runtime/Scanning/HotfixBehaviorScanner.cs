using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.CompilerServices;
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

    internal static HotfixBehaviorScanResult ScanCandidate(Assembly assembly, IReadOnlyList<Type> requiredServiceContracts,
        HotfixAssemblyLoadContext context) => Scan([assembly], null, requiredServiceContracts, context);

    private static HotfixBehaviorScanResult Scan(
        IReadOnlyList<Assembly> assemblies,
        IReadOnlyList<Type>? includedTypes,
        IReadOnlyList<Type>? requiredServiceContracts,
        HotfixAssemblyLoadContext? loadContext = null)
    {
        var methods = new List<HotfixMethodBinding>();
        var services = new List<HotfixServiceMethodBinding>();
        var lifecycles = new List<HotfixLifecycleBinding>();
        var httpEndpoints = new List<HotfixHttpEndpointMethodBinding>();
        var actorMethods = new List<HotfixActorMethodDescriptor>();
        var timerMethods = new List<HotfixTimerMethodDescriptor>();
        var actorStartups = new List<ActorStartupDeclaration>();
        var actorPlacements = new List<ActorPlacementDeclaration>();
        var actorLifecycles = new Dictionary<Type, ActorLifecycleMethods>();
        var startupServices = new List<ServiceDescriptor>();
        var diagnostics = new List<string>();
        var keys = new HashSet<HotfixMethodKey>();
        var actorMethodKeys = new HashSet<string>(StringComparer.Ordinal);
        var timerMethodKeys = new HashSet<string>(StringComparer.Ordinal);
        var serviceKeys = new HashSet<string>(StringComparer.Ordinal);
        var httpServiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var startupActors = new HashSet<Type>();
        var invalidStartupActors = new HashSet<Type>();
        var placementActors = new HashSet<Type>();
        var serviceImplementations = new Dictionary<Type, HashSet<Type>>();
        var included = includedTypes is null ? null : new HashSet<Type>(includedTypes);
        var scanTypes = new List<(Type Type, HotfixContractIndex? Index)>();
        HotfixContractIndex? manifest = null;
        var startupHooks = new List<(Type Type, MethodInfo? Actors, MethodInfo? Services)>();

        foreach (var assembly in assemblies
                     .Distinct()
                     .OrderBy(static assembly => assembly.FullName, StringComparer.Ordinal))
        {
            Type[] assemblyTypes;
            HotfixContractIndex? index;
            try
            {
                index = HotfixContractIndex.Read(assembly, out assemblyTypes);
                if (assemblies.Count == 1) manifest = index;
            }
            catch (ReflectionTypeLoadException exception)
            {
                diagnostics.Add($"Could not load all types from hotfix assembly '{assembly.FullName}': {exception.Message}");
                foreach (var loaderException in exception.LoaderExceptions
                             .Where(static item => item is not null)
                             .OrderBy(static item => item!.Message, StringComparer.Ordinal))
                {
                    diagnostics.Add(loaderException!.Message);
                }

                continue;
            }

            catch (Exception exception) when (exception is InvalidOperationException or CustomAttributeFormatException
                or TypeLoadException or FileLoadException or FileNotFoundException or AmbiguousMatchException or ArgumentException)
            {
                diagnostics.Add($"Cannot read Hotfix manifest from '{assembly.FullName}': {exception.Message}");
                continue;
            }

            foreach (var type in assemblyTypes.OrderBy(static type => type.FullName, StringComparer.Ordinal))
            {
                if (included is not null && !included.Contains(type))
                {
                    continue;
                }

                scanTypes.Add((type, index));
            }
        }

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
            var behaviorActorType = GetHotfixBehaviorActorType(type);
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
            else if (index is null && type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                         BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Any(method => method.IsDefined(typeof(ActorTimerAttribute), false)))
            {
                diagnostics.Add($"Actor timer methods on '{type.FullName}' require [HotfixBehaviorOf] on the containing type.");
            }

            var isStartupType = IsHotfixStartupType(type);
            if (index is null && !isStartupType && HasHotfixStartupMethodAttribute(type))
            {
                var actorsAttribute = GetAttributeName(typeof(HotfixConfigureActorsAttribute));
                var servicesAttribute = GetAttributeName(typeof(HotfixConfigureServicesAttribute));
                var startupAttribute = GetAttributeName(typeof(HotfixStartupAttribute));
                diagnostics.Add($"Hotfix startup method attributes [{actorsAttribute}] and [{servicesAttribute}] on '{type.FullName}' require [{startupAttribute}] on the containing type.");
            }

            if (isStartupType && startupConflicts.Length == 0)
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
                if (!serviceImplementations.TryGetValue(serviceContract, out var implementations))
                {
                    implementations = [];
                    serviceImplementations.Add(serviceContract, implementations);
                }

                implementations.Add(type);
                ScanServiceType(index, type, serviceBinding, services, lifecycles, diagnostics, serviceKeys);
            }
        }

        foreach (var contract in (requiredServiceContracts ?? Array.Empty<Type>())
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

        // Collect declarations for every module before executing any application configuration.
        if (diagnostics.Count == 0)
        {
            foreach (var hooks in startupHooks)
                InvokeStartupHooks(hooks.Type, hooks.Actors, hooks.Services, actorStartups, actorPlacements,
                    startupServices, diagnostics, startupActors, invalidStartupActors, placementActors);
        }

        return new HotfixBehaviorScanResult(
            methods,
            services,
            actorMethods,
            actorStartups,
            actorPlacements,
            actorLifecycles
                .OrderBy(static item => item.Key.FullName, StringComparer.Ordinal)
                .Select(static item => item.Value.ToDescriptor(item.Key))
                .ToArray(),
            timerMethods,
            startupServices,
            diagnostics)
        {
            Manifest = manifest,
            Lifecycles = lifecycles,
            HttpEndpoints = httpEndpoints
                .OrderBy(static endpoint => endpoint.Endpoint.Service, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static endpoint => endpoint.Endpoint.Method, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static endpoint => endpoint.Endpoint.RoutePattern, StringComparer.OrdinalIgnoreCase)
                .ToArray()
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
        HotfixContractIndex? index, Type serviceType,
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
        var methods = index?.Methods(serviceType, HotfixEntryKind.Http) ?? serviceType.GetMethods(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        var handlerCount = 0;
        foreach (var method in methods)
        {
            var attribute = method.GetCustomAttribute<LakonaHttpEndpointAttribute>();
            // Match compiler discovery: unannotated non-public helpers and
            // special/disposal methods are implementation details. Explicit
            // declarations always reach shape validation.
            if (attribute is null && (!method.IsPublic || method.IsSpecialName || IsDisposalMethod(method)))
            {
                continue;
            }

            if (attribute is null)
            {
                diagnostics.Add(
                    $"Application HTTP service method '{serviceType.FullName}.{method.Name}' must declare [LakonaHttpEndpoint].");
                continue;
            }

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

    private static bool IsHotfixStartupType(Type type)
    {
        return HasAttribute(type, typeof(HotfixStartupAttribute));
    }

    private static bool HasHotfixStartupMethodAttribute(Type type)
    {
        return type
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Any(method =>
                HasAttribute(method, typeof(HotfixConfigureActorsAttribute)) ||
                HasAttribute(method, typeof(HotfixConfigureServicesAttribute)));
    }

    private static void CollectStartupHooks(
        HotfixContractIndex? index, Type startupType,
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
        HotfixContractIndex? index, HotfixEntryKind kind, Type startupType,
        Type attributeType,
        Type parameterType,
        List<string> diagnostics)
    {
        var methods = index?.Methods(startupType, kind).ToArray() ?? startupType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => HasAttribute(method, attributeType))
            .ToArray();

        if (methods.Length == 0)
        {
            return null;
        }

        if (methods.Length != 1)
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
            (HasAttribute(method, typeof(HotfixConfigureActorsAttribute)) &&
                HasAttribute(method, typeof(HotfixConfigureServicesAttribute))) ||
            method.ReturnType != typeof(void) ||
            parameters.Length != 1 ||
            parameters[0].ParameterType != parameterType)
        {
            diagnostics.Add($"Hotfix startup '{startupType.FullName}' method marked [{GetAttributeName(attributeType)}] must be public static void with one by-value {parameterType.Name} parameter, non-generic and synchronous, with only one configuration attribute.");
            return null;
        }

        return method;
    }

    private static bool HasAttribute(MemberInfo member, Type attributeType)
    {
        return member.CustomAttributes.Any(attribute => string.Equals(
            attribute.AttributeType.FullName,
            attributeType.FullName,
            StringComparison.Ordinal));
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

    private static Type? GetHotfixBehaviorActorType(Type type)
    {
        var loadContext = AssemblyLoadContext.GetLoadContext(type.Assembly);
        if (loadContext is not null)
        {
            loadContext.Resolving += ResolveLoadedAssembly;
        }

        try
        {
            foreach (var attribute in type.CustomAttributes)
            {
                if (!string.Equals(
                        attribute.AttributeType.FullName,
                        typeof(HotfixBehaviorOfAttribute).FullName,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                if (attribute.ConstructorArguments.Count == 1 &&
                    attribute.ConstructorArguments[0].Value is Type actorType)
                {
                    return actorType;
                }
            }

            return null;
        }
        finally
        {
            if (loadContext is not null)
            {
                loadContext.Resolving -= ResolveLoadedAssembly;
            }
        }
    }

    private static Assembly? ResolveLoadedAssembly(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => AssemblyName.ReferenceMatchesDefinition(assemblyName, assembly.GetName()));
    }

    private static IReadOnlyList<HotfixServiceBindingDescriptor> GetHotfixServiceContracts(
        HotfixContractIndex? index, Type type,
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
        var contracts = (index?.LifecycleContracts(type) ?? type.GetInterfaces()
            .Where(contract => LifecycleContractMethods(contract).Any(method =>
                method.GetParameters().Any(parameter => IsLifecycleCall(parameter.ParameterType)))))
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
        HotfixContractIndex? index, Type behaviorType,
        Type stateType,
        List<HotfixMethodBinding> methods,
        List<HotfixActorMethodDescriptor> actorMethods,
        Dictionary<Type, ActorLifecycleMethods> actorLifecycles,
        List<string> diagnostics,
        HashSet<HotfixMethodKey> keys,
        HashSet<string> actorMethodKeys)
    {
        var isActorBehavior = IsLakonaActorType(stateType);
        var loadContext = AssemblyLoadContext.GetLoadContext(behaviorType.Assembly);
        if (loadContext is not null)
        {
            loadContext.Resolving += ResolveLoadedAssembly;
        }

        try
        {
            if (isActorBehavior)
            {
                ScanActorLifecycleMethods(index, behaviorType, stateType, actorLifecycles, diagnostics);
            }
            else
            {
                RejectActorLifecycleMethodsOnNonActorBehavior(behaviorType, stateType, diagnostics);
            }

            var candidates = index?.Methods(behaviorType, HotfixEntryKind.Actor)
                ?? LegacyBehaviorMethods(behaviorType, isActorBehavior, diagnostics);
            foreach (var method in candidates)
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

                if (isActorBehavior)
                {
                    ScanActorApiMethod(index?.Entry(method), behaviorType, stateType, method, actorMethods, diagnostics, actorMethodKeys);
                }
            }
        }
        finally
        {
            if (loadContext is not null)
            {
                loadContext.Resolving -= ResolveLoadedAssembly;
            }
        }
    }

    private static IEnumerable<MethodInfo> LegacyBehaviorMethods(Type behavior, bool actor, List<string> diagnostics)
    {
        foreach (var method in behavior.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (method.IsSpecialName || method.IsDefined(typeof(ActorTimerAttribute), false)) continue;
            if (actor && method.IsDefined(typeof(Actors.ActorIgnoreAttribute), false))
            {
                if (method.IsDefined(typeof(Actors.ActorMethodAttribute), false))
                    diagnostics.Add($"Hotfix behavior method '{behavior.FullName}.{method.Name}' cannot declare both [ActorMethod] and [ActorIgnore].");
                continue;
            }
            if (actor && (method.IsDefined(typeof(ActorStartAttribute), false) || method.IsDefined(typeof(ActorStopAttribute), false)))
                continue;
            yield return method;
        }
    }

    private static void ScanActorLifecycleMethods(
        HotfixContractIndex? index, Type behaviorType,
        Type actorType,
        Dictionary<Type, ActorLifecycleMethods> actorLifecycles,
        List<string> diagnostics)
    {
        var candidates = index is null
            ? behaviorType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            : index.Methods(behaviorType, HotfixEntryKind.ActorStart).Concat(index.Methods(behaviorType, HotfixEntryKind.ActorStop));
        foreach (var method in candidates)
        {
            var isStart = method.IsDefined(typeof(ActorStartAttribute), inherit: false);
            var isStop = method.IsDefined(typeof(ActorStopAttribute), inherit: false);
            if (!isStart && !isStop)
            {
                continue;
            }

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

    private static void RejectActorLifecycleMethodsOnNonActorBehavior(
        Type behaviorType,
        Type stateType,
        List<string> diagnostics)
    {
        foreach (var method in behaviorType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (!method.IsDefined(typeof(ActorStartAttribute), inherit: false) &&
                !method.IsDefined(typeof(ActorStopAttribute), inherit: false))
            {
                continue;
            }

            diagnostics.Add($"Hotfix actor lifecycle method '{behaviorType.FullName}.{method.Name}' requires actor type '{stateType.FullName}' to implement Lakona.Game.Server.Actors.IActor.");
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
        HotfixEntryAttribute? entry, Type behaviorType,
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

        string wireName;
        string methodKey;
        if (entry is not null)
        {
            wireName = entry.WireName!;
            methodKey = entry.ActorKey!;
        }
        else
        {
            if (!TryResolveActorMethodWireName(method, diagnostics, out wireName)) return;
            methodKey = HotfixActorApiMetadata.CreateMethodKey(
                HotfixActorApiMetadata.CreateTypeIdentity(actorType), wireName,
                HotfixActorApiMetadata.CreateTypeIdentity(requestType),
                resultType is null ? HotfixActorApiMetadata.VoidResultType : HotfixActorApiMetadata.CreateTypeIdentity(resultType));
        }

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
            method, entry?.ActorId));
    }

    private static bool TryResolveActorMethodWireName(
        MethodInfo method,
        List<string> diagnostics,
        out string wireName)
    {
        var attribute = method.CustomAttributes.FirstOrDefault(static candidate =>
            candidate.AttributeType == typeof(Lakona.Game.Server.Actors.ActorMethodAttribute));
        if (attribute is null)
        {
            wireName = method.Name;
            return true;
        }

        if (attribute.ConstructorArguments.Count == 1 &&
            attribute.ConstructorArguments[0].Value is string explicitName &&
            !string.IsNullOrWhiteSpace(explicitName))
        {
            wireName = explicitName;
            return true;
        }

        diagnostics.Add(
            $"Hotfix behavior actor API method '{method.DeclaringType?.FullName}.{method.Name}' must declare a non-empty [ActorMethod] wire name.");
        wireName = method.Name;
        return false;
    }

    private static void ScanActorTimerMethods(HotfixContractIndex? index, Type behaviorType, Type actorType,
        List<HotfixTimerMethodDescriptor> timerMethods, List<string> diagnostics, HashSet<string> keys)
    {
        foreach (var method in index?.Methods(behaviorType, HotfixEntryKind.Timer) ?? behaviorType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                     BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            if (!method.IsDefined(typeof(ActorTimerAttribute), false)) continue;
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

    private static bool IsLakonaActorType(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (IsLakonaActorTypeName(current))
            {
                return true;
            }

            foreach (var interfaceType in current.GetInterfaces())
            {
                if (IsLakonaActorTypeName(interfaceType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsLakonaActorTypeName(Type type)
    {
        var fullName = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName;
        if (!string.Equals(type.Assembly.GetName().Name, "Lakona.Game.Server", StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(fullName, "Lakona.Game.Server.Actors.IActor", StringComparison.Ordinal) ||
            string.Equals(fullName, "Lakona.Game.Server.Actors.Actor", StringComparison.Ordinal) ||
            string.Equals(fullName, "Lakona.Game.Server.Actors.Actor`1", StringComparison.Ordinal);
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
        HotfixContractIndex? manifest, Type serviceType,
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

        var publicDeclaredMethods = manifest?.Methods(serviceType, HotfixEntryKind.Rpc)
            ?? serviceType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(method => !method.IsSpecialName).ToArray();
        if (publicDeclaredMethods.Any(static method => method.IsStatic && !IsDisposalMethod(method)))
        {
            diagnostics.Add($"Hotfix service '{serviceType.FullName}' must expose instance entry methods only.");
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
        var contractMethods = contractType.GetMethods();
        var byId = new Dictionary<int, MethodInfo>();
        foreach (var member in contractMethods)
        {
            if (TryGetServiceMethodId(member, out var id) && !byId.TryAdd(id, member))
                diagnostics.Add($"Duplicate stable RPC method id {id} on '{contractType.FullName}'.");
        }
        foreach (var method in publicDeclaredMethods.Where(static method => !method.IsStatic))
        {
            if (IsDisposalMethod(method))
            {
                continue;
            }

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

            MethodInfo? contractMethod;
            int methodId;
            if (manifest is not null)
            {
                methodId = manifest.Entry(method).RpcMethodId;
                // Only the stable interface can have changed since compilation. Bind by
                // ID and verify the loaded signature before accepting the candidate.
                if (!byId.TryGetValue(methodId, out contractMethod) || contractMethod.Name != method.Name ||
                    contractMethod.GetParameters() is not [{ ParameterType: var expected }] || expected != requestType)
                {
                    diagnostics.Add($"Hotfix manifest method '{serviceType.FullName}.{method.Name}' does not match '{contractType.FullName}' RPC method id {methodId} with request '{requestType}'.");
                    continue;
                }
            }
            else
            {
                contractMethod = ResolveContractMethod(contractType, method, requestType, diagnostics);
                if (contractMethod is null) continue;
                if (!TryGetServiceMethodId(contractMethod, out methodId))
                {
                    diagnostics.Add($"Hotfix service method '{serviceType.FullName}.{method.Name}' maps to contract method '{contractType.FullName}.{contractMethod.Name}' without a stable method id attribute.");
                    continue;
                }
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

    private static bool IsDisposalMethod(MethodInfo method)
    {
        if (method.Name == nameof(IDisposable.Dispose) &&
            method.ReturnType == typeof(void) &&
            method.GetParameters().Length == 0)
        {
            return true;
        }

        return method.Name == nameof(IAsyncDisposable.DisposeAsync) &&
            method.ReturnType == typeof(ValueTask) &&
            method.GetParameters().Length == 0;
    }

    private static bool TryGetServiceMethodId(MethodInfo method, out int methodId)
    {
        var rpcMethod = method.GetCustomAttribute<RpcMethodAttribute>();
        if (rpcMethod is not null)
        {
            methodId = rpcMethod.MethodId;
            return true;
        }

        foreach (var attribute in method.CustomAttributes)
        {
            if (!string.Equals(
                    attribute.AttributeType.FullName,
                    typeof(RpcMethodAttribute).FullName,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (attribute.ConstructorArguments.Count == 1 &&
                attribute.ConstructorArguments[0].Value is int id)
            {
                methodId = id;
                return true;
            }
        }

        methodId = 0;
        return false;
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

    private static MethodInfo? ResolveContractMethod(
        Type contractType,
        MethodInfo serviceMethod,
        Type requestType,
        List<string> diagnostics)
    {
        var matches = contractType.GetMethods()
            .Where(method => method.Name == serviceMethod.Name &&
                method.GetParameters() is [{ ParameterType: var parameter }] && parameter == requestType)
            .ToArray();

        if (matches.Length == 1)
        {
            return matches[0];
        }

        diagnostics.Add(matches.Length == 0
            ? $"Hotfix service method '{serviceMethod.DeclaringType?.FullName}.{serviceMethod.Name}' does not match a method on contract '{contractType.FullName}'."
            : $"Hotfix service method '{serviceMethod.DeclaringType?.FullName}.{serviceMethod.Name}' matches more than one method on contract '{contractType.FullName}'.");
        return null;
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
