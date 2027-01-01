using System.Text.RegularExpressions;
using Lakona.Game.Server.Configuration;

namespace Lakona.Game.Server.Hosting;

public sealed class LakonaRpcServiceCatalog
{
    private static readonly Regex ServiceNamePattern = new(
        "^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$",
        RegexOptions.CultureInvariant);

    private readonly Dictionary<string, LakonaRpcServiceDescriptor> _byName;

    private LakonaRpcServiceCatalog(Dictionary<string, LakonaRpcServiceDescriptor> byName)
    {
        _byName = byName;
    }

    public static LakonaRpcServiceCatalog FromTypes(IReadOnlyList<Type> binderTypes)
    {
        ArgumentNullException.ThrowIfNull(binderTypes);

        var byName = new Dictionary<string, LakonaRpcServiceDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var binderType in binderTypes)
        {
            if (!typeof(LakonaRpcServiceBinder).IsAssignableFrom(binderType))
            {
                throw new InvalidOperationException(
                    $"RPC service binder type '{binderType.FullName}' must inherit {nameof(LakonaRpcServiceBinder)}.");
            }

            var attributes = binderType.GetCustomAttributes(typeof(LakonaRpcServiceAttribute), inherit: false)
                .Cast<LakonaRpcServiceAttribute>()
                .ToArray();
            if (attributes.Length != 1)
            {
                throw new InvalidOperationException(
                    $"RPC service binder type '{binderType.FullName}' must declare exactly one {nameof(LakonaRpcServiceAttribute)}.");
            }

            var name = attributes[0].Name.ToLowerInvariant();
            if (!ServiceNamePattern.IsMatch(attributes[0].Name))
            {
                throw new InvalidOperationException(
                    $"RPC service name '{attributes[0].Name}' on '{binderType.FullName}' must be lower-case kebab-case.");
            }

            if (byName.ContainsKey(name))
            {
                throw new InvalidOperationException($"RPC service name '{name}' is already registered.");
            }

            byName.Add(name, new LakonaRpcServiceDescriptor(name, binderType));
        }

        return new LakonaRpcServiceCatalog(byName);
    }

    internal IReadOnlyList<(string Name, Type BinderType)> ResolveServices(LakonaGameEndpointOptions endpoint, string? path = null)
    {
        string Field(IReadOnlyList<string> values, string name, int index) =>
            path is null ? name : values.PathAt(index, $"{path}:{name}");

        IReadOnlyList<string> names = endpoint.RpcServices;
        if (endpoint.RpcServices is ["*"])
            names = _byName.Keys.Order(StringComparer.Ordinal).ToArray();
        else if (endpoint.RpcServices.Contains("*"))
            throw new InvalidOperationException($"{(path is null ? "" : path + ":")}RpcServices on endpoint '{endpoint.Transport}' must use '*' alone or list explicit service names.");

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < endpoint.ExcludeRpcServices.Count; index++)
            ResolveBinder(endpoint.ExcludeRpcServices[index], excluded,
                Field(endpoint.ExcludeRpcServices, nameof(endpoint.ExcludeRpcServices), index), endpoint.Transport);

        var selected = new List<(string Name, Type BinderType)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < names.Count; index++)
        {
            var name = names[index];
            var binder = ResolveBinder(name, seen, Field(names, nameof(endpoint.RpcServices), index), endpoint.Transport);
            if (!excluded.Contains(name))
                selected.Add((name, binder));
        }

        return selected;
    }

    private Type ResolveBinder(string name, HashSet<string> seen, string setting, string transport)
    {
        if (string.IsNullOrWhiteSpace(name) || !_byName.TryGetValue(name, out var descriptor))
            throw new InvalidOperationException($"RPC service '{name}' in {setting} on endpoint '{transport}' has no registered binder.");
        if (!seen.Add(name))
            throw new InvalidOperationException($"RPC service '{name}' is configured more than once in {setting} on endpoint '{transport}'.");
        return descriptor.BinderType;
    }

    public bool TryGet(string name, out LakonaRpcServiceDescriptor descriptor)
    {
        if (_byName.TryGetValue(name, out var found))
        {
            descriptor = found;
            return true;
        }

        descriptor = null!;
        return false;
    }
}

public sealed record LakonaRpcServiceDescriptor(string Name, Type BinderType);
