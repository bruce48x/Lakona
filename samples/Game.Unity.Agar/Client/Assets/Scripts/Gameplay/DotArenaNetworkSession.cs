#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Rpc;
using Client.Generated;
using Shared.Interfaces;
using Lakona.Game.Client;
using Lakona.Game.Client.ReliablePush;
using Lakona.Game.Client.Sessions;
#if UNITY_INCLUDE_TESTS
using Rpc.Testing;
#endif

namespace SampleClient.Gameplay
{
    internal sealed class DotArenaNetworkSession
    {
        // Detach under the gate. No network operation or asynchronous cleanup
        // can mutate the next owner's services, credentials or replay requests.
        private readonly object _gate = new object();
        private readonly Action<Exception?> _onDisconnected;
        private readonly InMemoryReliablePushCursorStore _controlReliablePushCursors = new InMemoryReliablePushCursorStore();
        private volatile Control? _control;
        private volatile Realtime? _realtime;
        private long _controlRpcSerial;
        private long _realtimeRpcSerial;
#if UNITY_INCLUDE_TESTS
        private volatile bool _networkGateOpen = true;
        private readonly TestTransportGate _testTransportGate = new TestTransportGate();
#endif

        private sealed class Control
        {
            public readonly LakonaGameClient Client;
            public readonly Action<Exception?> Disconnected;
            public string PlayerId = string.Empty;
            public string Token = string.Empty;
            public volatile IPlayerService? Player;

            public Control(DotArenaNetworkSession owner, LakonaGameClient client)
            {
                Client = client;
                Disconnected = error => owner.DisconnectControl(this, error);
                Client.Disconnected += Disconnected;
            }
        }

        private sealed class Realtime
        {
            public readonly LakonaGameClient Client;
            public readonly RealtimeAttachRequest Request;
            public readonly Action<Exception?> Disconnected;
            public readonly Action<LakonaGameConnectionStateChange> StateChanged;
            public TaskCompletionSource<RealtimeAttachReply?>? Ready =
                new TaskCompletionSource<RealtimeAttachReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
            public volatile IBattleService? Battle;
            public bool ReplayPending;
            public bool Refreshing;

            public Realtime(DotArenaNetworkSession owner, LakonaGameClient client, RealtimeAttachRequest request)
            {
                Client = client;
                Request = request;
                Disconnected = error => owner.DisconnectRealtime(this, error);
                StateChanged = change => owner.ObserveRecovery(this, change);
                Client.Disconnected += Disconnected;
                Client.ConnectionStateChanged += StateChanged;
            }

            public bool Connected => Battle != null && Client.IsConnected;
            public bool CanRefresh => ReplayPending && !Refreshing && Connected &&
                Client.Snapshot.Phase == ClientSessionPhase.Active;
        }

        public DotArenaNetworkSession(Action<Exception?> onDisconnected) => _onDisconnected = onDisconnected;

        public bool HasAuthenticatedSession => _control?.Player != null;
        public bool IsConnected => _control is { Player: not null } control && control.Client.IsConnected;
        public bool IsRecovering => _control?.Client.ConnectionState == LakonaGameConnectionState.Reconnecting;
        public bool IsConnecting => _control is { Player: null };
        public bool IsRealtimeConnected => _realtime?.Connected == true;
        public bool IsRealtimeConnecting => _realtime is { Battle: null };
        public bool CanSubmitGameplayInput => IsRealtimeConnected;
        public string ControlSessionId => _control?.Client.Snapshot.SessionId ?? string.Empty;
        public string RealtimeSessionId => _realtime?.Client.Snapshot.SessionId ?? string.Empty;
        public long ControlRpcSerial => Interlocked.Read(ref _controlRpcSerial);
        public long RealtimeRpcSerial => Interlocked.Read(ref _realtimeRpcSerial);
        public bool ControlReliablePushEnabled => _control?.Client.ReliablePushEnabled ?? false;
        public bool RealtimeReliablePushEnabled => _realtime?.Client.ReliablePushEnabled ?? false;
        public long ControlLastReliableSequence => _control?.Client.Snapshot.LastReliableSequence ?? 0;

        public async Task<LoginReply> ConnectAndLoginAsync(
            string host, int port, string path, string account, string password,
            bool guestLogin, IPlayerCallback callback, CancellationToken cancellationToken)
        {
#if UNITY_INCLUDE_TESTS
            if (!_networkGateOpen) throw new InvalidOperationException("The test network gate is closed.");
#endif
            Control owner;
            lock (_gate)
            {
                if (_control != null)
                    throw new InvalidOperationException("A control session already exists or login is in progress.");
                var options = WebSocketRpcClientFactory.CreateOptions(host, port, path
#if UNITY_INCLUDE_TESTS
                    , _testTransportGate
#endif
                );
                options.ReliablePushCursorStore = _controlReliablePushCursors;
                owner = _control = new Control(this, new LakonaGameClient(options, callback));
                Interlocked.Increment(ref _controlRpcSerial);
            }

            try
            {
                await owner.Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                if (_control != owner) throw new OperationCanceledException();
                var api = owner.Client.Api.Shared;
                var reply = await api.Login.LoginAsync(new LoginRequest
                {
                    Account = account, Password = password, GuestLogin = guestLogin
                }).ConfigureAwait(false);

                lock (_gate)
                {
                    if (_control != owner) throw new OperationCanceledException();
                    if (reply.Code == 0)
                    {
                        owner.PlayerId = reply.PlayerId;
                        owner.Token = reply.Token;
                        owner.Player = api.Player;
                        return reply;
                    }
                    _control = null;
                }
                await ReleaseControlAsync(owner, false).ConfigureAwait(false);
                return reply;
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_control != owner) throw new OperationCanceledException("Control login superseded.", ex);
                    _control = null;
                }
                await ReleaseControlAsync(owner, false).ConfigureAwait(false);
                throw;
            }
        }

        public async Task SubmitInputAsync(InputMessage input)
        {
            var owner = _realtime;
            if (owner != null && owner.Connected)
                await owner.Battle!.SubmitInputAsync(input).ConfigureAwait(false);
        }

        public Task SubmitMatchResultAsync(MatchReportSubmission submission, FrameSyncMatchResult result)
        {
            var owner = _realtime;
            return submission.SendAsync(owner?.Connected == true ? owner.Battle : null,
                owner?.Request.RoomId ?? string.Empty, owner?.Request.MatchId ?? string.Empty, result);
        }

        public async Task StartMatchmakingAsync(CancellationToken cancellationToken = default)
        {
            var owner = _control;
            if (owner?.Player == null || string.IsNullOrWhiteSpace(owner.PlayerId)) return;
            await owner.Player.StartMatchmakingAsync(new MatchmakingRequest
                { PlayerId = owner.PlayerId, Token = owner.Token }).ConfigureAwait(false);
        }

        public async Task CancelMatchmakingAsync(CancellationToken cancellationToken = default)
        {
            var owner = _control;
            if (owner?.Player == null || string.IsNullOrWhiteSpace(owner.PlayerId)) return;
            await owner.Player.CancelMatchmakingAsync(new CancelMatchmakingRequest
                { PlayerId = owner.PlayerId, Token = owner.Token }).ConfigureAwait(false);
        }

        public async Task<LeaderboardReply> GetLeaderboardAsync(int topN, CancellationToken cancellationToken = default)
        {
            var player = _control?.Player;
            if (player == null) return new LeaderboardReply { Code = 1, Message = "Not connected." };
            return await player.GetLeaderboardAsync(new LeaderboardRequest { TopN = topN }).ConfigureAwait(false);
        }

        public Task<RealtimeAttachReply?> EnsureRealtimeConnectedAsync(
            RealtimeConnectionInfo realtimeConnection, IBattleCallback callback, CancellationToken cancellationToken)
        {
#if UNITY_INCLUDE_TESTS
            if (!_networkGateOpen) return Task.FromResult<RealtimeAttachReply?>(null);
#endif
            if (realtimeConnection?.Transport != RealtimeTransportKind.Kcp)
                return Task.FromResult<RealtimeAttachReply?>(null);

            Realtime? previous;
            Realtime owner;
            lock (_gate)
            {
                previous = _realtime;
                if (previous != null && previous.Request.RoomId == realtimeConnection.RoomId &&
                    previous.Request.MatchId == realtimeConnection.MatchId)
                {
                    if (previous.Battle == null) return previous.Ready!.Task;
                    if (!previous.Connected) return Task.FromCanceled<RealtimeAttachReply?>(new CancellationToken(true));
                    return Task.FromResult<RealtimeAttachReply?>(new RealtimeAttachReply
                    {
                        PlayerId = previous.Request.PlayerId,
                        RoomId = previous.Request.RoomId,
                        MatchId = previous.Request.MatchId
                    });
                }

                var options = KcpRpcClientFactory.CreateOptions(realtimeConnection.Host, realtimeConnection.Port
#if UNITY_INCLUDE_TESTS
                    , _testTransportGate
#endif
                );
                owner = _realtime = new Realtime(this, new LakonaGameClient(options, callback), new RealtimeAttachRequest
                {
                    PlayerId = _control?.PlayerId ?? string.Empty,
                    Token = string.IsNullOrWhiteSpace(realtimeConnection.SessionToken)
                        ? _control?.Token ?? string.Empty : realtimeConnection.SessionToken,
                    RoomId = realtimeConnection.RoomId ?? string.Empty,
                    MatchId = realtimeConnection.MatchId ?? string.Empty
                });
                Interlocked.Increment(ref _realtimeRpcSerial);
            }

            var pending = owner.Ready!.Task;
            _ = AttachAsync(previous, owner, cancellationToken);
            return pending;
        }

        private async Task AttachAsync(Realtime? previous, Realtime owner, CancellationToken cancellationToken)
        {
            Exception? failure = null;
            try
            {
                if (previous != null) await ReleaseRealtimeAsync(previous).ConfigureAwait(false);
                if (_realtime != owner) return;
                await owner.Client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                if (_realtime != owner) return;
                var service = owner.Client.Api.Shared.Battle;
                var reply = await service.AttachRealtimeAsync(owner.Request).ConfigureAwait(false);
                if (reply.Code == 0)
                {
                    lock (_gate)
                    {
                        if (_realtime != owner) return;
                        owner.Battle = service;
                        owner.Ready!.TrySetResult(reply);
                        owner.Ready = null; // Let the initial frame history go after delivery.
                    }
                    return;
                }
            }
            catch (Exception ex) { failure = ex; }

            lock (_gate)
            {
                if (_realtime != owner) return;
                _realtime = null;
            }
            await ReleaseRealtimeAsync(owner, cancelPending: false).ConfigureAwait(false);
            if (failure == null) owner.Ready!.TrySetResult(null);
            else if (failure is OperationCanceledException) owner.Ready!.TrySetCanceled();
            else owner.Ready!.TrySetException(failure);
        }

        private void ObserveRecovery(Realtime owner, LakonaGameConnectionStateChange change)
        {
            if (change.PreviousState != LakonaGameConnectionState.Reconnecting ||
                change.CurrentState != LakonaGameConnectionState.Connected) return;
            lock (_gate)
                if (_realtime == owner) owner.ReplayPending = true;
        }

        public bool ShouldRefreshRealtimeReplayAfterRecovery()
        {
            lock (_gate) return _realtime?.CanRefresh == true;
        }

        public async Task<RealtimeAttachReply?> RefreshRealtimeReplayAfterRecoveryAsync()
        {
            Realtime owner;
            lock (_gate)
            {
                if (_realtime?.CanRefresh != true) return null;
                owner = _realtime;
                owner.ReplayPending = false;
                owner.Refreshing = true;
            }
            try
            {
                RealtimeAttachReply reply;
                try { reply = await owner.Battle!.AttachRealtimeAsync(owner.Request).ConfigureAwait(false); }
                catch (Exception ex) when (_realtime != owner || !owner.Connected)
                {
                    throw new OperationCanceledException("Realtime recovery superseded.", ex);
                }
                if (_realtime != owner || !owner.Connected)
                    throw new OperationCanceledException("Realtime recovery superseded.");
                return reply.Code == 0 ? reply : null;
            }
            finally
            {
                lock (_gate) owner.Refreshing = false;
            }
        }

        public Task DisposeAsync(bool logout = true)
        {
            Realtime? realtime;
            Control? control;
            lock (_gate)
            {
                realtime = _realtime;
                control = _control;
                _realtime = null;
                _control = null;
            }
            return Task.WhenAll(ReleaseRealtimeAsync(realtime), ReleaseControlAsync(control, logout));
        }

        public Task DisposeRealtimeAsync()
        {
            Realtime? owner;
            lock (_gate)
            {
                owner = _realtime;
                _realtime = null;
            }
            return ReleaseRealtimeAsync(owner);
        }

        private static async Task ReleaseControlAsync(Control? owner, bool logout)
        {
            if (owner == null) return;
            owner.Client.Disconnected -= owner.Disconnected;
            try
            {
                if (logout && owner.Player != null && owner.Client.IsConnected)
                    await owner.Player.LogoutAsync(new LogoutRequest()).ConfigureAwait(false);
            }
            catch (Exception) { /* Best effort on the retired connection. */ }
            await CloseAsync(owner.Client).ConfigureAwait(false);
        }

        private static async Task ReleaseRealtimeAsync(Realtime? owner, bool cancelPending = true)
        {
            if (owner == null) return;
            owner.Client.Disconnected -= owner.Disconnected;
            owner.Client.ConnectionStateChanged -= owner.StateChanged;
            if (cancelPending) owner.Ready?.TrySetCanceled();
            await CloseAsync(owner.Client).ConfigureAwait(false);
        }

        private static async Task CloseAsync(LakonaGameClient client)
        {
            try { await client.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* Terminal cleanup cannot alter the current login. */ }
        }

        private void DisconnectControl(Control owner, Exception? error)
        {
            lock (_gate)
            {
                if (_control != owner || owner.Player == null) return;
                _control = null;
            }
            _ = ReleaseControlAsync(owner, false);
            _onDisconnected(error);
        }

        private void DisconnectRealtime(Realtime owner, Exception? error)
        {
            lock (_gate)
            {
                if (_realtime != owner || owner.Battle == null) return;
                _realtime = null;
            }
            _ = ReleaseRealtimeAsync(owner);
            if (!HasAuthenticatedSession) _onDisconnected(error);
        }

#if UNITY_INCLUDE_TESTS
        public async Task SetNetworkGateForTestAsync(bool open)
        {
            if (_networkGateOpen == open) return;
            _networkGateOpen = open;
            await _testTransportGate.SetOpenAsync(open).ConfigureAwait(false);
        }
#endif
    }
}
