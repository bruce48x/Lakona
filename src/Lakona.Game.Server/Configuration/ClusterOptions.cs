namespace Lakona.Game.Server.Configuration;

/// <summary>
/// Configures low-level cluster runtime services derived from game runtime configuration.
/// </summary>
public sealed class ClusterOptions
{
    /// <summary>
    /// Gets the node id used by cluster membership and route ownership.
    /// </summary>
    public string NodeId { get; init; } = "gateway-1";

    /// <summary>
    /// Gets advertised endpoint URIs keyed by endpoint role or transport.
    /// </summary>
    public IReadOnlyDictionary<string, string> AdvertisedEndpoints { get; init; } =
        new Dictionary<string, string>
        {
            ["cluster"] = "tcp://127.0.0.1:21000"
        };

    /// <summary>
    /// Gets the legacy timeout projection for custom consumers. Built-in RPC paths
    /// use connection, probe and invocation budgets independently.
    /// </summary>
    public int SendTimeoutMilliseconds { get; init; } = DefaultSendTimeoutMilliseconds;

    internal const int DefaultSendTimeoutMilliseconds = 3000;
}
