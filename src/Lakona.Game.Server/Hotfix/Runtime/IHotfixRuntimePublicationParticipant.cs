namespace Lakona.Game.Server.Hotfix;

public interface IHotfixRuntimePublicationParticipant
{
    /// <summary>Checks the candidate before publication or during standalone validation.</summary>
    /// <remarks>
    /// Release candidate leases within the callback or via independently completing work.
    /// Standalone validation closes admission and waits for those leases before returning.
    /// Never wait for the manager operation or a subsequent reload to release one.
    /// </remarks>
    ValueTask ValidateAsync(
        HotfixRuntimeSnapshot previous,
        HotfixRuntimeSnapshot candidate,
        CancellationToken cancellationToken = default)
    {
        return default;
    }

    ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
        HotfixRuntimeSnapshot previous,
        HotfixRuntimeSnapshot candidate,
        CancellationToken cancellationToken = default);
}

public interface IHotfixRuntimePublicationTransaction : IAsyncDisposable
{
    ValueTask ActivateAsync(CancellationToken cancellationToken = default);

    ValueTask CommitAsync(CancellationToken cancellationToken = default);

    ValueTask RollbackAsync(CancellationToken cancellationToken = default);
}

public sealed class NoopHotfixRuntimePublicationTransaction : IHotfixRuntimePublicationTransaction
{
    public static NoopHotfixRuntimePublicationTransaction Instance { get; } = new();

    private NoopHotfixRuntimePublicationTransaction() { }

    public ValueTask ActivateAsync(CancellationToken cancellationToken = default) => default;

    public ValueTask CommitAsync(CancellationToken cancellationToken = default) => default;

    public ValueTask RollbackAsync(CancellationToken cancellationToken = default) => default;

    public ValueTask DisposeAsync() => default;
}
