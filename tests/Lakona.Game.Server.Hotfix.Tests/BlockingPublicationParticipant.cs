namespace Lakona.Game.Server.Hotfix.Tests;

internal sealed class BlockingPublicationParticipant : IHotfixRuntimePublicationParticipant
{
    private TaskCompletionSource? _activationStarted;
    private TaskCompletionSource? _releaseActivation;

    public Task BlockNextActivation()
    {
        _activationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _releaseActivation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _activationStarted.Task;
    }

    public void ReleaseActivation() =>
        (_releaseActivation ?? throw new InvalidOperationException("Activation was not configured to block."))
        .TrySetResult();

    public void RejectActivation() =>
        (_releaseActivation ?? throw new InvalidOperationException("Activation was not configured to block."))
        .TrySetException(new InvalidOperationException("Activation rejected."));

    public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
        HotfixRuntimeSnapshot previous,
        HotfixRuntimeSnapshot candidate,
        CancellationToken cancellationToken = default)
    {
        var activationStarted = _activationStarted;
        var releaseActivation = _releaseActivation;
        _activationStarted = null;
        return new ValueTask<IHotfixRuntimePublicationTransaction>(
            activationStarted is null || releaseActivation is null
                ? NoopHotfixRuntimePublicationTransaction.Instance
                : new BlockingTransaction(activationStarted, releaseActivation));
    }

    private sealed class BlockingTransaction(
        TaskCompletionSource activationStarted,
        TaskCompletionSource releaseActivation)
        : IHotfixRuntimePublicationTransaction
    {
        public async ValueTask ActivateAsync(CancellationToken cancellationToken = default)
        {
            activationStarted.TrySetResult();
            await releaseActivation.Task.WaitAsync(cancellationToken);
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken = default) => default;

        public ValueTask RollbackAsync(CancellationToken cancellationToken = default) => default;

        public ValueTask DisposeAsync() => default;
    }
}
