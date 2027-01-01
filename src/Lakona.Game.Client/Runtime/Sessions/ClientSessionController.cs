using System;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Abstractions;
using Lakona.Game.Client.ReliablePush;

namespace Lakona.Game.Client.Sessions
{
    public sealed class ClientSessionController
    {
        private readonly ReliablePushInbox _reliablePushInbox;
        private readonly object _gate = new object();
        private ClientSessionSnapshot _snapshot = new ClientSessionSnapshot(ClientSessionPhase.SignedOut, null, 0);
        private string? _resumeTicket;
        private SessionLoad? _pending;
        private bool _closed;

        public ClientSessionController(ReliablePushInbox? reliablePushInbox = null)
        {
            _reliablePushInbox = reliablePushInbox ?? new ReliablePushInbox();
        }

        public ClientSessionSnapshot Snapshot
        {
            get { lock (_gate) return ReadSnapshot(); }
        }

        private ClientSessionSnapshot ReadSnapshot() =>
            _snapshot.SessionId is null ? _snapshot : new ClientSessionSnapshot(
                _snapshot.Phase, _snapshot.SessionId, _reliablePushInbox.LastReceivedSequence,
                _snapshot.Termination, _snapshot.Failure);

        // Capture credentials and their receipt cursor in the same session transition.
        internal (string? Ticket, ClientSessionSnapshot Session) ReadBinding()
        {
            lock (_gate) return (_resumeTicket, ReadSnapshot());
        }

        public void MarkConnecting()
        {
            lock (_gate)
                if (!IsTerminalPhase(_snapshot.Phase)) SetPhase(ClientSessionPhase.Connecting);
        }

        public void MarkReady()
        {
            lock (_gate)
                if (_snapshot.Phase == ClientSessionPhase.Connecting) SetPhase(ClientSessionPhase.Ready);
        }

        public void MarkConnectionFailed(ClientConnectionFailure failure)
        {
            if (failure == null) throw new ArgumentNullException(nameof(failure));
            lock (_gate) Reset(ClientSessionPhase.ConnectionFailed, failure: failure);
        }

        public void StartSession(string sessionId, long lastReliableSequence = 0)
        {
            lock (_gate)
            {
                ThrowIfClosed();
                if (_snapshot.Phase == ClientSessionPhase.ConnectionFailed) return;
                if (_resumeTicket is not null && _snapshot.SessionId == sessionId) return;
                Publish(sessionId, lastReliableSequence, null);
            }
        }

        // One reservation owns each storage read. Reusing an ID after an end or
        // replacement cannot make an earlier reservation current again.
        internal SessionLoad? BeginLoad(string sessionId, string? ticket, bool managedManual = false)
        {
            lock (_gate)
            {
                ThrowIfClosed();
                if (string.IsNullOrWhiteSpace(sessionId))
                    throw new ArgumentException("Session id is required.", nameof(sessionId));
                if (managedManual)
                {
                    if (_pending is not null)
                        throw new InvalidOperationException("A Game Session is already being established.");
                    if (_snapshot.Phase == ClientSessionPhase.Active && _snapshot.SessionId == sessionId) return null;
                    if (_snapshot.Phase != ClientSessionPhase.Ready)
                        throw new InvalidOperationException("A manual Game Session requires a ready, unbound connection.");
                }
                if (_snapshot.Phase == ClientSessionPhase.ConnectionFailed) return null;
                if (ticket is null && _resumeTicket is not null && _snapshot.SessionId == sessionId) return null;
                return _pending = new SessionLoad(this, sessionId, ticket);
            }
        }

        private void Publish(string sessionId, long sequence, string? ticket)
        {
            _reliablePushInbox.StartSession(sessionId, sequence);
            _pending = null;
            _resumeTicket = ticket;
            _snapshot = new ClientSessionSnapshot(ClientSessionPhase.Active, sessionId, sequence);
        }

        internal void Close()
        {
            lock (_gate)
            {
                _closed = true;
                _pending = null;
            }
        }

        private void ThrowIfClosed()
        {
            if (_closed) throw new ObjectDisposedException(nameof(LakonaGameClientCore));
        }

        internal sealed class SessionLoad : IDisposable
        {
            private readonly ClientSessionController _owner;
            private readonly string _id;
            private readonly string? _ticket;

            internal SessionLoad(ClientSessionController owner, string id, string? ticket)
            {
                _owner = owner;
                _id = id;
                _ticket = ticket;
            }

            internal ValueTask<long> LoadAsync(CancellationToken token) =>
                _owner._reliablePushInbox.LoadSessionSequenceAsync(_id, token);

            internal bool TryFail(Exception error)
            {
                lock (_owner._gate)
                {
                    if (!ReferenceEquals(_owner._pending, this)) return false;
                    _owner.Reset(ClientSessionPhase.ConnectionFailed, failure: new ClientConnectionFailure(
                        ClientConnectionFailureKind.ReliablePushCursorLoadFailed, error.Message));
                    return true;
                }
            }

            internal bool TryCommit(long sequence)
            {
                lock (_owner._gate)
                {
                    if (!ReferenceEquals(_owner._pending, this)) return false;
                    _owner.Publish(_id, sequence, _ticket);
                    return true;
                }
            }

            public void Dispose()
            {
                lock (_owner._gate)
                    if (ReferenceEquals(_owner._pending, this)) _owner._pending = null;
            }
        }

        // Only an established session can be resumed. Failure of the connection
        // after a definitive session outcome must not replace that outcome.
        internal bool TryBeginRecovery(bool hasFactory, out string? failure)
        {
            lock (_gate)
            {
                failure = null;
                if (IsTerminalPhase(_snapshot.Phase)) return false;
                if (_snapshot.SessionId is null)
                    failure = "The connection closed before a Game Session was established.";
                else if (_resumeTicket is null)
                    failure = "The Game Session has no resume ticket.";
                else if (!hasFactory)
                    failure = "Automatic recovery requires a transport factory.";
                if (failure is not null)
                {
                    Reset(ClientSessionPhase.ConnectionFailed,
                        failure: new ClientConnectionFailure(ClientConnectionFailureKind.Disconnected, failure));
                    return false;
                }
                SetPhase(ClientSessionPhase.Reconnecting);
                return true;
            }
        }

        public void MarkReconnecting()
        {
            lock (_gate)
                if (!IsTerminalPhase(_snapshot.Phase)) SetPhase(ClientSessionPhase.Reconnecting);
        }

        public void MarkRecovered()
        {
            lock (_gate)
                if (_snapshot.Phase == ClientSessionPhase.Reconnecting && _snapshot.SessionId is not null)
                    SetPhase(ClientSessionPhase.Active);
        }

        public void MarkRefreshRequired()
        {
            lock (_gate)
            {
                if (IsTerminalPhase(_snapshot.Phase))
                {
                    _pending = null;
                    return;
                }
                _resumeTicket = null;
                SetPhase(ClientSessionPhase.RefreshRequired);
            }
        }

        public void ApplySessionTerminationNotice(SessionTerminationNotice notice)
        {
            if (notice is null) throw new ArgumentNullException(nameof(notice));
            lock (_gate)
            {
                // A notice may arrive before the first cursor load publishes an ID.
                if (_snapshot.SessionId is null && _pending is null) return;
                _pending = null;
                if (!IsTerminalPhase(_snapshot.Phase)) Reset(ClientSessionPhase.Terminated, notice);
            }
        }

        public void MarkStateLost()
        {
            lock (_gate)
            {
                _pending = null;
                if (!IsTerminalPhase(_snapshot.Phase)) Reset(ClientSessionPhase.StateLost);
            }
        }

        public void EndSession()
        {
            lock (_gate) Reset(ClientSessionPhase.SignedOut);
        }

        private void Reset(ClientSessionPhase phase, SessionTerminationNotice? termination = null,
            ClientConnectionFailure? failure = null)
        {
            _pending = null;
            _reliablePushInbox.Reset();
            _resumeTicket = null;
            _snapshot = new ClientSessionSnapshot(phase, null, 0, termination, failure);
        }

        private void SetPhase(ClientSessionPhase phase)
        {
            if (phase is ClientSessionPhase.Reconnecting or ClientSessionPhase.RefreshRequired or ClientSessionPhase.Connecting)
                _pending = null;
            _snapshot = new ClientSessionSnapshot(phase, _snapshot.SessionId, _snapshot.LastReliableSequence,
                _snapshot.Termination, null);
        }

        private static bool IsTerminalPhase(ClientSessionPhase phase) =>
            phase is ClientSessionPhase.RefreshRequired
                or ClientSessionPhase.StateLost
                or ClientSessionPhase.Terminated
                or ClientSessionPhase.ConnectionFailed;
    }
}
