using System;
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

        public void StartSession(string sessionId, long lastReliableSequence = 0) =>
            StartSession(sessionId, lastReliableSequence, null);

        internal void StartSession(string sessionId, long lastReliableSequence, string? ticket)
        {
            lock (_gate)
            {
                if (_snapshot.Phase == ClientSessionPhase.ConnectionFailed) return;
                _reliablePushInbox.StartSession(sessionId, lastReliableSequence);
                if (ticket is not null || _snapshot.SessionId != sessionId) _resumeTicket = ticket;
                _snapshot = new ClientSessionSnapshot(ClientSessionPhase.Active, sessionId, lastReliableSequence);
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
                if (IsTerminalPhase(_snapshot.Phase)) return;
                _resumeTicket = null;
                SetPhase(ClientSessionPhase.RefreshRequired);
            }
        }

        public void ApplySessionTerminationNotice(SessionTerminationNotice notice)
        {
            if (notice is null) throw new ArgumentNullException(nameof(notice));
            lock (_gate)
                if (_snapshot.SessionId is not null && !IsTerminalPhase(_snapshot.Phase))
                    Reset(ClientSessionPhase.Terminated, notice);
        }

        public void MarkStateLost()
        {
            lock (_gate)
                if (!IsTerminalPhase(_snapshot.Phase)) Reset(ClientSessionPhase.StateLost);
        }

        public void EndSession()
        {
            lock (_gate) Reset(ClientSessionPhase.SignedOut);
        }

        private void Reset(ClientSessionPhase phase, SessionTerminationNotice? termination = null,
            ClientConnectionFailure? failure = null)
        {
            _reliablePushInbox.Reset();
            _resumeTicket = null;
            _snapshot = new ClientSessionSnapshot(phase, null, 0, termination, failure);
        }

        private void SetPhase(ClientSessionPhase phase) =>
            _snapshot = new ClientSessionSnapshot(phase, _snapshot.SessionId, _snapshot.LastReliableSequence,
                _snapshot.Termination, null);

        private static bool IsTerminalPhase(ClientSessionPhase phase) =>
            phase is ClientSessionPhase.RefreshRequired
                or ClientSessionPhase.StateLost
                or ClientSessionPhase.Terminated
                or ClientSessionPhase.ConnectionFailed;
    }
}
