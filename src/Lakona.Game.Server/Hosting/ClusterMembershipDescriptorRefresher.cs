namespace Lakona.Game.Server.Hosting;

// Startup can prepare complete capabilities while normal distributed work
// remains closed. An ordinary descriptor refresh cannot bypass admission.
internal interface IStartupDescriptorPublisher
{
    ValueTask PublishForStartupAsync(CancellationToken cancellationToken);
}

internal sealed class ClusterMembershipDescriptorRefresher(
    MembershipTableHostedService membership)
    : IClusterNodeDescriptorRefresher, IStartupDescriptorPublisher
{
    public ValueTask PublishForStartupAsync(CancellationToken cancellationToken) =>
        membership.RefreshDescriptorAsync(cancellationToken, preparingStartup: true);

    public ValueTask RefreshAsync(CancellationToken cancellationToken = default)
    {
        return membership.RefreshDescriptorAsync(cancellationToken);
    }

    public async ValueTask MarkUnavailableAsync()
    {
        await membership.MarkUnavailableAsync().ConfigureAwait(false);
    }
}
