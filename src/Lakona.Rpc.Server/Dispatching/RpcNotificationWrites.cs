namespace Lakona.Rpc.Server;

/// <summary>
/// Accounts for notifications even when the publishing request has already returned.
/// The session cancels the shared lifetime and joins admitted writes before releasing state.
/// </summary>
internal sealed class RpcNotificationWrites(CancellationToken lifetime)
{
    private readonly object _gate = new();
    private int _active;
    private bool _closed;
    private TaskCompletionSource? _drained;

    public Write Enter(CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        lock (_gate)
        {
            lifetime.ThrowIfCancellationRequested();
            if (_closed)
                throw new OperationCanceledException("RPC session is closing.", lifetime);

            var linked = caller.CanBeCanceled && caller != lifetime
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, caller)
                : null;
            _active++;
            return new Write(this, linked, linked?.Token ?? lifetime);
        }
    }

    public Task Close()
    {
        lock (_gate)
        {
            _closed = true;
            if (_active == 0)
                return Task.CompletedTask;
            return (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void Exit()
    {
        lock (_gate)
        {
            if (--_active == 0)
                _drained?.TrySetResult();
        }
    }

    // Each send owns exactly one lease, declared before its frame and released after it.
    internal readonly struct Write(RpcNotificationWrites owner, CancellationTokenSource? linked, CancellationToken token) : IDisposable
    {
        public CancellationToken Token => token;

        public void Dispose()
        {
            linked?.Dispose();
            owner.Exit();
        }
    }
}
