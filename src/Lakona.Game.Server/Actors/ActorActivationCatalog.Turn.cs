namespace Lakona.Game.Server.Actors;

internal sealed partial class ActorActivationCatalog
{
    // Nested self-calls share the root turn. Escaped continuations lose its
    // authority as soon as their own frame exits.
    internal static object? ActiveTurnIdentity =>
        CurrentTurn.Value is { IsActive: true } turn ? turn.Identity : null;

    // ExecutionContext copies carry the same frame. Siblings must contend for
    // its one child slot, while a properly nested call gets a frame of its own.
    private sealed class ActorTurnScope : IAsyncDisposable
    {
        private readonly ActorTurnScope? _parent;
        private readonly ActorTurnScope _root;
        private volatile bool _active = true;
        private volatile bool _deactivationRequested;
        private bool _hasChild;
        private TaskCompletionSource? _drained;

        internal ActorTurnScope(ActorCell cell, ActorTurnScope? parent = null)
        {
            Cell = cell;
            _parent = parent;
            _root = parent?._root ?? this;
        }

        internal ActorCell Cell { get; }
        internal object Identity => _root;
        internal bool IsActive => _active;
        internal bool DeactivationRequested => _root._deactivationRequested;

        internal ActorTurnScope EnterChild()
        {
            lock (this)
            {
                ThrowIfClosed();
                if (_hasChild)
                    throw new InvalidOperationException(
                        "Parallel Actor self-calls are not supported. Await the previous self-call before starting another.");
                _hasChild = true;
                return new ActorTurnScope(Cell, this);
            }
        }

        internal void RequestDeactivation()
        {
            lock (this)
            {
                ThrowIfClosed();
                _root._deactivationRequested = true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            Task? drain = null;
            lock (this)
            {
                _active = false;
                if (_hasChild)
                {
                    // A parent can exit or throw before awaiting a started call.
                    // Keep the mailbox turn exclusive until the full chain unwinds.
                    _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    drain = _drained.Task;
                }
            }
            if (drain is not null) await drain.ConfigureAwait(false);
            _parent?.ReleaseChild();
        }

        private void ReleaseChild()
        {
            lock (this)
            {
                _hasChild = false;
                _drained?.TrySetResult();
            }
        }

        private void ThrowIfClosed()
        {
            if (!_active) throw new InvalidOperationException("The actor turn has already completed.");
        }
    }
}
