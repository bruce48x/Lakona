namespace Lakona.Game.Server.Hosting;

public interface IClusterNodeDescriptorRefresher
{
    ValueTask RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently fences the local process from distributed admission.
    /// Once initiated, this terminal transition runs to its bounded drain result
    /// and cannot be canceled by the caller.
    /// Completion proves local withdrawal only. Read <see cref="ClusterShutdownStatus"/>
    /// for the separate membership publication result when using the built-in host.
    /// </summary>
    ValueTask MarkUnavailableAsync();
}
