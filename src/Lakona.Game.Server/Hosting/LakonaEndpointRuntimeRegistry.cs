using Lakona.Game.Server.Configuration;
using Lakona.Rpc.Core;

namespace Lakona.Game.Server.Hosting;

internal sealed record LakonaEndpointTransportRegistration(
    string Name,
    Func<LakonaGameEndpointOptions, CancellationToken, ValueTask<IRpcConnectionAcceptor>> Factory);

internal sealed record LakonaEndpointSerializerRegistration(
    string Name,
    Func<IRpcSerializer> Factory);

// Registration metadata is safe to inspect before creating serializers or opening listeners.
internal sealed class LakonaEndpointRegistrations(
    IEnumerable<LakonaEndpointTransportRegistration> transports,
    IEnumerable<LakonaEndpointSerializerRegistration> serializers)
{
    public IReadOnlyDictionary<string, LakonaEndpointTransportRegistration> Transports { get; } =
        BuildRegistry(transports, static item => item.Name, "endpoint transport");
    public IReadOnlyDictionary<string, LakonaEndpointSerializerRegistration> Serializers { get; } =
        BuildRegistry(serializers, static item => item.Name, "endpoint serializer");

    private static IReadOnlyDictionary<string, TRegistration> BuildRegistry<TRegistration>(
        IEnumerable<TRegistration> registrations,
        Func<TRegistration, string> getName,
        string kind)
    {
        var result = new Dictionary<string, TRegistration>(StringComparer.OrdinalIgnoreCase);
        foreach (var registration in registrations)
        {
            var name = getName(registration).Trim().ToLowerInvariant();
            if (!result.TryAdd(name, registration))
            {
                throw new InvalidOperationException($"The {kind} '{name}' is registered more than once.");
            }
        }

        return result;
    }
}

internal sealed class LakonaEndpointRuntimeRegistry
{
    private readonly IReadOnlyDictionary<string, LakonaEndpointTransportRegistration> _transports;
    private readonly IReadOnlyDictionary<string, IRpcSerializer> _endpointSerializers;

    public LakonaEndpointRuntimeRegistry(LakonaEndpointRegistrations registrations, LakonaEndpointSerializerOwner serializerOwner)
    {
        _transports = registrations.Transports;
        _endpointSerializers = registrations.Serializers.ToDictionary(
                static pair => pair.Key,
                pair => serializerOwner.Create(pair.Key, pair.Value.Factory),
                StringComparer.OrdinalIgnoreCase);
    }

    public IRpcSerializer GetEndpointSerializer(string profileId) =>
        !string.IsNullOrWhiteSpace(profileId) && _endpointSerializers.TryGetValue(profileId.Trim(), out var serializer)
            ? serializer
            : throw MissingRegistration("endpoint serializer", profileId);

    public static string NormalizeSerializerProfile(string name) => Normalize(name);

    public async ValueTask<IRpcConnectionAcceptor> CreateAcceptorAsync(
        LakonaGameEndpointOptions endpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var name = Normalize(endpoint.Transport);
        if (!_transports.TryGetValue(name, out var registration))
        {
            throw MissingRegistration("endpoint transport", name);
        }

        return await registration.Factory(endpoint, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Endpoint transport factory '{name}' returned null.");
    }

    private static InvalidOperationException MissingRegistration(string kind, string name)
    {
        return new InvalidOperationException(
            $"The configured {kind} '{name}' is not registered. Register the implementation during server startup.");
    }

    private static string Normalize(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant();
    }
}
