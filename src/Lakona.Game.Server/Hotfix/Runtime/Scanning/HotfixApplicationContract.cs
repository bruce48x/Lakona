using System.Reflection;
using System.Runtime.Loader;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.BuildTag;

namespace Lakona.Game.Server.Hotfix.Scanning;

// A ServerApp owns one stable marker, including when it declares zero services.
// Only stable types may survive here across candidate reloads.
internal sealed class HotfixApplicationContract
{
    private readonly Type marker;

    private HotfixApplicationContract(Type marker)
    {
        this.marker = marker;
        BuildTag = HotfixBuildTag.Get(marker.Assembly);
        var services = new Dictionary<Type, Type>();
        foreach (var requirement in Assembly.GetCustomAttributes<HotfixRequiredServiceAttribute>())
        {
            if (requirement.Contract is not { IsInterface: true, ContainsGenericParameters: false } contract ||
                requirement.CallType is not { IsGenericTypeDefinition: true } call ||
                call.GetGenericArguments().Length != 1 || !services.TryAdd(contract, call))
                throw new InvalidOperationException($"Invalid or duplicate RPC requirement in '{Assembly.FullName}'. Rebuild ServerApp.");
        }
        RequiredServices = services;
        HostAssemblyNames = services.Keys.Select(type => type.Assembly)
            .Append(Assembly).Append(typeof(HotfixApplicationContract).Assembly)
            .Select(assembly => assembly.GetName().Name!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
    }

    internal Assembly Assembly => marker.Assembly;
    internal string BuildTag { get; }
    internal IReadOnlyDictionary<Type, Type> RequiredServices { get; }
    internal IReadOnlyList<string> HostAssemblyNames { get; }

    internal static HotfixApplicationContract FromApp(Assembly app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var marker = ReadMarker(app);
        if (marker.Assembly != app || app.IsCollectible)
            throw new InvalidOperationException($"'{app.FullName}' must be a stable ServerApp with its own application marker.");
        return new HotfixApplicationContract(marker);
    }

    internal static HotfixApplicationContract FromHotfix(Assembly hotfix) =>
        FromApp(ReadMarker(hotfix).Assembly);

    internal void ValidateOwner(Assembly hotfix)
    {
        var actual = ReadMarker(hotfix);
        if (actual != marker || hotfix == Assembly)
            throw new InvalidOperationException(
                $"Hotfix '{hotfix.GetName().Name}' targets '{actual.Assembly.FullName}', expected ServerApp '{Assembly.FullName}'. Rebuild Hotfix against this App.");
        var candidate = HotfixBuildTag.Get(hotfix);
        if (BuildTag.Length == 0 || BuildTag != candidate)
            throw new InvalidOperationException(
                $"Hotfix LakonaBuildTag '{candidate}' does not match Server.App '{BuildTag}'. " +
                "Import Lakona.Hotfix.targets and rebuild both projects with the same BuildTag.props.");
    }

    private static Type ReadMarker(Assembly assembly)
    {
        using var scope = AssemblyLoadContext.EnterContextualReflection(assembly);
        return assembly.GetCustomAttribute<HotfixApplicationAttribute>()?.Marker
            ?? throw new InvalidOperationException(
                $"'{assembly.FullName}' is missing [HotfixApplication]. Rebuild ServerApp and Hotfix with the matching Lakona.Game.Server package.");
    }
}
