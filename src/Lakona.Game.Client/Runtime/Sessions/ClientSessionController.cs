using System;
using Lakona.Game.Abstractions;
using Lakona.Game.Client.ReliablePush;

namespace Lakona.Game.Client.Sessions
{
    public sealed class ClientSessionController
    {
        private readonly ReliablePushInbox _reliablePushInbox;

        public ClientSessionController(ReliablePushInbox? reliablePushInbox = null)
        {
            _reliablePushInbox = reliablePushInbox ?? new ReliablePushInbox();
            Snapshot = new ClientSessionSnapshot(ClientSessionPhase.SignedOut, null, 0);
        }

        private ClientSessionSnapshot _snapshot;
        public ClientSessionSnapshot Snapshot
        {
            get
            {
                var snapshot = _snapshot;
                return snapshot.SessionId is null ? snapshot : new ClientSessionSnapshot(
                    snapshot.Phase, snapshot.SessionId, _reliablePushInbox.LastReceivedSequence,
                    snapshot.Termination, snapshot.Failure);
            }
            private set => _snapshot = value;
        }

        public void MarkConnecting()
        {
            if (!IsTerminalPhase(Snapshot.Phase))
            {
                SetPhase(ClientSessionPhase.Connecting);
            }
        }

        public void MarkReady()
        {
            if (Snapshot.Phase == ClientSessionPhase.Connecting)
            {
                SetPhase(ClientSessionPhase.Ready);
            }
        }

        public void MarkConnectionFailed(ClientConnectionFailure failure)
        {
            if (failure == null)
            {
                throw new ArgumentNullException(nameof(failure));
            }

            _reliablePushInbox.Reset();
            Snapshot = new ClientSessionSnapshot(
                ClientSessionPhase.ConnectionFailed,
                null,
                0,
                null,
                failure);
        }

        public void StartSession(string sessionId, long lastReliableSequence = 0)
        {
            if (Snapshot.Phase == ClientSessionPhase.ConnectionFailed)
            {
                return;
            }

            _reliablePushInbox.StartSession(sessionId, lastReliableSequence);
            Snapshot = new ClientSessionSnapshot(
                ClientSessionPhase.Active,
                sessionId,
                _reliablePushInbox.LastReceivedSequence,
                null,
                null);
        }

        public void MarkReconnecting()
        {
            if (!IsTerminalPhase(Snapshot.Phase))
            {
                SetPhase(ClientSessionPhase.Reconnecting);
            }
        }

        public void MarkRecovered()
        {
            if (Snapshot.Phase == ClientSessionPhase.Reconnecting && Snapshot.SessionId is not null)
            {
                SetPhase(ClientSessionPhase.Active);
            }
        }

        public void MarkRefreshRequired()
        {
            if (!IsTerminalPhase(Snapshot.Phase))
                SetPhase(ClientSessionPhase.RefreshRequired);
        }

        public void ApplySessionTerminationNotice(SessionTerminationNotice notice)
        {
            if (notice is null)
            {
                throw new ArgumentNullException(nameof(notice));
            }

            if (Snapshot.SessionId is null)
            {
                return;
            }

            _reliablePushInbox.Reset();
            Snapshot = new ClientSessionSnapshot(ClientSessionPhase.Terminated, null, 0, notice, null);
        }

        public void MarkStateLost()
        {
            _reliablePushInbox.Reset();
            Snapshot = new ClientSessionSnapshot(ClientSessionPhase.StateLost, null, 0, null, null);
        }

        public void EndSession()
        {
            _reliablePushInbox.Reset();
            Snapshot = new ClientSessionSnapshot(ClientSessionPhase.SignedOut, null, 0, null, null);
        }

        private void SetPhase(ClientSessionPhase phase)
        {
            Snapshot = new ClientSessionSnapshot(
                phase,
                Snapshot.SessionId,
                _reliablePushInbox.LastReceivedSequence,
                Snapshot.Termination,
                null);
        }

        private static bool IsTerminalPhase(ClientSessionPhase phase)
        {
            return phase is ClientSessionPhase.RefreshRequired
                or ClientSessionPhase.StateLost
                or ClientSessionPhase.Terminated
                or ClientSessionPhase.ConnectionFailed;
        }
    }
}
