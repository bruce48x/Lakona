using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix.Abstractions;

namespace Lakona.Game.Server.Hotfix.Scanning;

// Owned by this scan only. Keeping the modules or MethodInfos in a process-wide
// cache would pin the collectible context after a reload.
internal sealed class HotfixContractIndex
{
    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance |
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly Dictionary<(Type, HotfixEntryKind), List<MethodInfo>> methods = [];
    private readonly Dictionary<MethodInfo, HotfixEntryAttribute> entries = [];
    private readonly Dictionary<Type, Type[]> lifecycleContracts = [];

    private HotfixContractIndex(Assembly assembly, Type[] modules)
    {
        Assembly = assembly;
        Modules = modules;
    }

    internal Assembly Assembly { get; }
    internal Type[] Modules { get; }
    internal IEnumerable<Type> LifecycleContracts(Type type) => lifecycleContracts.GetValueOrDefault(type) ?? [];

    internal static HotfixContractIndex Read(Assembly assembly, HotfixApplicationContract? application = null)
    {
        using var scope = AssemblyLoadContext.EnterContextualReflection(assembly);
        var manifest = assembly.GetCustomAttribute<HotfixManifestAttribute>()
            ?? throw new InvalidOperationException(
                $"Hotfix assembly '{assembly.GetName().Name}' is missing [HotfixManifest]. Rebuild with the matching Lakona.Game.Server package and LakonaProjectRole=Hotfix.");
        if (manifest.Version != 1)
            throw new InvalidOperationException($"Unsupported Hotfix manifest version {manifest.Version} in '{assembly.FullName}'. Rebuild with the matching Game.Server compiler.");
        application?.ValidateOwner(assembly);
        var modules = manifest.Modules?.ToHashSet();
        if (modules is null || modules.Count != manifest.Modules!.Length ||
            modules.Any(t => t is null || t.Assembly != assembly))
            throw new InvalidOperationException($"Invalid Hotfix manifest module list in '{assembly.FullName}'.");

        var index = new HotfixContractIndex(assembly, manifest.Modules);
        foreach (var lifecycle in assembly.GetCustomAttributes<HotfixLifecycleContractsAttribute>())
        {
            if (!modules.Contains(lifecycle.Module) || !lifecycle.Module.IsDefined(typeof(HotfixLifecycleAttribute)) ||
                lifecycle.Contracts is not { Length: > 0 } ||
                lifecycle.Contracts.Any(contract => contract is null || !contract.IsInterface || !contract.IsAssignableFrom(lifecycle.Module)) ||
                !index.lifecycleContracts.TryAdd(lifecycle.Module, lifecycle.Contracts))
                throw new InvalidOperationException($"Invalid Hotfix lifecycle manifest entry in '{assembly.FullName}'.");
        }
        foreach (var entry in assembly.GetCustomAttributes<HotfixEntryAttribute>())
        {
            if (!modules.Contains(entry.Module) || !Enum.IsDefined(entry.Kind) ||
                string.IsNullOrEmpty(entry.Method) || entry.ParameterTypes is null || entry.ParameterTypes.Any(t => t is null))
                throw new InvalidOperationException($"Invalid Hotfix manifest entry in '{assembly.FullName}'.");
            var method = entry.Module.GetMethod(entry.Method, 0, Declared | BindingFlags.ExactBinding,
                binder: null, types: entry.ParameterTypes, modifiers: null);
            if (method is null || !index.entries.TryAdd(method, entry))
                throw new InvalidOperationException($"Missing or duplicate Hotfix manifest method '{entry.Module.FullName}.{entry.Method}'.");
            if (!MatchesDeclaration(entry, method))
                throw new InvalidOperationException($"Invalid {entry.Kind} manifest entry for '{entry.Module.FullName}.{method.Name}'.");
            var key = (entry.Module, entry.Kind);
            if (!index.methods.TryGetValue(key, out var group)) index.methods.Add(key, group = []);
            group.Add(method);
        }
        var count = index.entries.Count + index.lifecycleContracts.Count;
        if (count != manifest.EntryCount)
            throw new InvalidOperationException($"Incomplete Hotfix manifest in '{assembly.FullName}': expected {manifest.EntryCount} entries, found {count}.");
        return index;
    }

    private static bool MatchesDeclaration(HotfixEntryAttribute entry, MethodInfo method)
    {
        if (method.IsSpecialName) return false;
        if (entry.Kind is HotfixEntryKind.ComponentStart or HotfixEntryKind.ComponentStop &&
            method.IsDefined(typeof(ComponentStartAttribute)) && method.IsDefined(typeof(ComponentStopAttribute)))
            throw new InvalidOperationException($"Component hook '{entry.Module.FullName}.{method.Name}' cannot declare both lifecycle attributes.");
        return entry.Kind switch
        {
            HotfixEntryKind.Actor => method.IsPublic && !method.IsStatic && entry.Module.IsDefined(typeof(HotfixBehaviorOfAttribute)) &&
                !string.IsNullOrWhiteSpace(entry.WireName) && !string.IsNullOrWhiteSpace(entry.ActorKey) &&
                ActorContractIdentity.Id(entry.ActorKey) == entry.ActorId,
            HotfixEntryKind.Rpc => method.IsPublic && !method.IsStatic && entry.Module.IsDefined(typeof(HotfixServiceAttribute)),
            HotfixEntryKind.Http => entry.Module.IsDefined(typeof(Http.LakonaHttpServiceAttribute)) &&
                method.IsDefined(typeof(Http.LakonaHttpEndpointAttribute)),
            HotfixEntryKind.Timer => BehaviorHook<ActorTimerAttribute>(),
            HotfixEntryKind.ActorStart => BehaviorHook<ActorStartAttribute>(),
            HotfixEntryKind.ActorStop => BehaviorHook<ActorStopAttribute>(),
            HotfixEntryKind.ConfigureActors => StartupHook<HotfixConfigureActorsAttribute>(),
            HotfixEntryKind.ConfigureServices => StartupHook<HotfixConfigureServicesAttribute>(),
            HotfixEntryKind.ComponentConfigureServices => ComponentHook<ComponentConfigureServicesAttribute>(),
            HotfixEntryKind.ComponentStart => ComponentHook<ComponentStartAttribute>(),
            HotfixEntryKind.ComponentStop => ComponentHook<ComponentStopAttribute>(),
            _ => false
        };

        bool BehaviorHook<T>() => (entry.Kind == HotfixEntryKind.Timer || method.IsPublic) &&
            entry.Module.IsDefined(typeof(HotfixBehaviorOfAttribute)) && method.IsDefined(typeof(T));
        bool StartupHook<T>() => entry.Module.IsDefined(typeof(HotfixStartupAttribute)) && method.IsDefined(typeof(T));
        bool ComponentHook<T>() => entry.Module.IsDefined(typeof(HotfixComponentAttribute)) && method.IsDefined(typeof(T));
    }

    internal IReadOnlyList<MethodInfo> Methods(Type type, HotfixEntryKind kind) =>
        methods.TryGetValue((type, kind), out var group) ? group : [];

    internal HotfixEntryAttribute Entry(MethodInfo method) => entries[method];
}
