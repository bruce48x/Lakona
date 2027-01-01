using Client.Generated;
using Lakona.Game.Client;
using Lakona.Game.Client.Sessions;
using SampleClient.Gameplay;
using Shared.Interfaces;
using Xunit;

namespace Game.Agar.Tests
{
    // Exercise the Unity wrapper with explicit RPC and disposal barriers.
    public sealed class NetworkSessionOwnershipTests
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
        private readonly CancellationToken ct = TestContext.Current.CancellationToken;
        private int disconnected;
        private readonly DotArenaNetworkSession session;

        public NetworkSessionOwnershipTests() => session = new DotArenaNetworkSession(_ => disconnected++);

        private Task<RealtimeAttachReply?> Attach(string room, Peer peer)
        {
            Peer.Next = peer;
            return session.EnsureRealtimeConnectedAsync(new RealtimeConnectionInfo
                { Transport = RealtimeTransportKind.Kcp, RoomId = room, MatchId = room }, null!, ct);
        }

        private Task<LoginReply> Login(Peer peer)
        {
            Peer.Next = peer;
            return session.ConnectAndLoginAsync("localhost", 1, "", "test", "", true, null!, ct);
        }

        [Theory]
        [InlineData("A")]
        [InlineData("B")]
        public async Task Old_disposal_and_late_disconnect_do_not_detach_the_replacement(string room)
        {
            var old = new Peer { HoldDisposal = new() };
            Assert.NotNull(await Attach("A", old));
            var late = old.Client!.CaptureDisconnect();
            var retiring = session.DisposeRealtimeAsync();
            Assert.False(retiring.IsCompleted);
            var current = new Peer();
            try
            {
                Assert.NotNull(await Attach(room, current));
                Assert.True(session.IsRealtimeConnected);
                late?.Invoke(new IOException("retired"));
                Assert.Equal(0, disconnected);
            }
            finally { old.HoldDisposal.SetResult(); await retiring.WaitAsync(Guard, ct); }
            Assert.True(session.IsRealtimeConnected);
            await session.SubmitInputAsync(new InputMessage());
            Assert.Equal(1, current.Inputs);
            current.Client!.CaptureDisconnect()!(null);
            Assert.False(session.IsRealtimeConnected);
            Assert.Equal(1, disconnected);
            Assert.Equal(1, current.Disposals);
        }

        [Fact]
        public async Task A_late_attach_failure_cannot_release_a_different_room()
        {
            var old = new Peer { Response = new() };
            var pending = Attach("A", old);
            Assert.False(pending.IsCompleted);
            var current = new Peer();
            await Attach("B", current);
            old.Response.SetException(new IOException("old attach"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Guard, ct));
            Assert.True(session.IsRealtimeConnected);
            Assert.Equal(0, current.Disposals);
            Assert.Equal(1, old.Disposals);
        }

        [Fact]
        public async Task Attach_failure_is_reported_after_the_failed_client_has_been_released()
        {
            var peer = new Peer { Response = new(), HoldDisposal = new() };
            var attempt = Attach("A", peer);
            var failure = new IOException("attach");
            peer.Response.SetException(failure);
            try
            {
                await peer.Disposing.Task.WaitAsync(Guard, ct);
                Assert.False(attempt.IsCompleted);
            }
            finally { peer.HoldDisposal.SetResult(); }
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => attempt.WaitAsync(Guard, ct)));
            Assert.False(session.IsRealtimeConnected);
            Assert.Equal(1, peer.Disposals);
            Assert.NotNull(await Attach("A", new Peer()).WaitAsync(Guard, ct));
        }

        [Fact]
        public async Task Disconnect_releases_each_active_client_once_and_does_not_log_out_on_realtime_loss()
        {
            var control = new Peer();
            var realtime = new Peer();
            await Login(control);
            await Attach("A", realtime);
            var lost = realtime.Client!.CaptureDisconnect()!;
            lost(null);
            lost(null);
            Assert.Equal(1, realtime.Disposals);
            Assert.True(session.HasAuthenticatedSession);
            Assert.False(session.IsRealtimeConnected);
            Assert.Equal(0, disconnected);
            control.Client!.CaptureDisconnect()!(null);
            Assert.Equal(1, control.Disposals);
            Assert.Equal(1, disconnected);
        }

        [Fact]
        public async Task Concurrent_same_room_attach_shares_one_attempt()
        {
            var current = new Peer { Response = new() };
            var first = Attach("A", current);
            var second = Attach("A", new Peer());
            Assert.False(second.IsCompleted);
            current.Response.SetResult(new RealtimeAttachReply { RoomId = "A" });
            Assert.NotNull(await first.WaitAsync(Guard, ct));
            Assert.NotNull(await second.WaitAsync(Guard, ct));
            Assert.Equal(1, current.Attachments);
        }

        [Fact]
        public async Task Recovery_between_render_ticks_schedules_one_replay_per_completed_recovery()
        {
            var current = new Peer();
            await Attach("A", current);
            current.Client!.Recover();
            Assert.True(session.ShouldRefreshRealtimeReplayAfterRecovery());
            current.Response = new();
            var pending = session.RefreshRealtimeReplayAfterRecoveryAsync();
            Assert.False(session.ShouldRefreshRealtimeReplayAfterRecovery());
            current.Client.Recover();
            Assert.False(session.ShouldRefreshRealtimeReplayAfterRecovery());
            current.Response.SetResult(new RealtimeAttachReply { RoomId = "A" });
            await pending.WaitAsync(Guard, ct);
            Assert.True(session.ShouldRefreshRealtimeReplayAfterRecovery());
            Assert.NotNull(await session.RefreshRealtimeReplayAfterRecoveryAsync());
            Assert.False(session.ShouldRefreshRealtimeReplayAfterRecovery());
            Assert.Equal(3, current.Attachments);
        }

        [Fact]
        public async Task Control_logout_cannot_clear_a_new_login_or_suppress_its_disconnect()
        {
            var old = new Peer { HoldDisposal = new() };
            await Login(old);
            var retiring = session.DisposeAsync();
            var current = new Peer();
            try { await Login(current); }
            finally { old.HoldDisposal.SetResult(); await retiring.WaitAsync(Guard, ct); }
            Assert.True(session.HasAuthenticatedSession);
            current.Client!.CaptureDisconnect()!(null);
            Assert.False(session.HasAuthenticatedSession);
            Assert.Equal(1, disconnected);
        }
    }
}

namespace Rpc
{
    internal static class WebSocketRpcClientFactory
    {
        public static Peer CreateOptions(string host, int port, string path) => Peer.Next;
    }
    internal static class KcpRpcClientFactory
    {
        public static Peer CreateOptions(string host, int port) => Peer.Next;
    }
}

namespace Client.Generated
{
    internal sealed class LakonaGameClient : IAsyncDisposable
    {
        public event Action<Exception?>? Disconnected;
        public event Action<LakonaGameConnectionStateChange>? ConnectionStateChanged;
        public LakonaGameConnectionState ConnectionState { get; private set; } = LakonaGameConnectionState.Connected;
        public bool IsConnected => ConnectionState == LakonaGameConnectionState.Connected;
        public bool ReliablePushEnabled => false;
        public ClientSessionSnapshot Snapshot => new(ClientSessionPhase.Active, "session", 0);
        public Peer Api { get; }
        public LakonaGameClient(Peer peer, object callback) { Api = peer; peer.Client = this; }
        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;
        public Action<Exception?>? CaptureDisconnect() => Disconnected;
        public void Recover()
        {
            ConnectionState = LakonaGameConnectionState.Reconnecting;
            ConnectionStateChanged?.Invoke(new(LakonaGameConnectionState.Connected, ConnectionState));
            ConnectionState = LakonaGameConnectionState.Connected;
            ConnectionStateChanged?.Invoke(new(LakonaGameConnectionState.Reconnecting, ConnectionState));
        }
        public async ValueTask DisposeAsync()
        {
            Api.Disposals++;
            Api.Disposing.TrySetResult();
            ConnectionState = LakonaGameConnectionState.Disposed;
            if (Api.HoldDisposal is { } hold) await hold.Task;
        }
    }

    internal sealed class Peer : IPlayerService, ILoginService, IBattleService
    {
        internal static Peer Next = null!;
        public object? ReliablePushCursorStore { get; set; }
        public Peer Shared => this;
        public IPlayerService Player => this;
        public ILoginService Login => this;
        public IBattleService Battle => this;
        public LakonaGameClient? Client;
        public int Attachments, Disposals, Inputs;
        public readonly TaskCompletionSource Disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RealtimeAttachReply>? Response;
        public TaskCompletionSource? HoldDisposal;

        public ValueTask<RealtimeAttachReply> AttachRealtimeAsync(RealtimeAttachRequest req)
        {
            Attachments++;
            if (Response != null) return new ValueTask<RealtimeAttachReply>(Response.Task);
            return new ValueTask<RealtimeAttachReply>(new RealtimeAttachReply { RoomId = req.RoomId, MatchId = req.MatchId });
        }
        public ValueTask SubmitInputAsync(InputMessage req) { Inputs++; return default; }
        public ValueTask<LoginReply> LoginAsync(LoginRequest req) => new(new LoginReply { PlayerId = "player", Token = "token" });
        public ValueTask LogoutAsync(LogoutRequest req) => default;
        public ValueTask StartMatchmakingAsync(MatchmakingRequest req) => throw new NotSupportedException();
        public ValueTask CancelMatchmakingAsync(CancelMatchmakingRequest req) => throw new NotSupportedException();
        public ValueTask<LeaderboardReply> GetLeaderboardAsync(LeaderboardRequest req) => throw new NotSupportedException();
        public ValueTask SubmitMatchResultAsync(FrameSyncMatchResult req) => throw new NotSupportedException();
        public ValueTask<MatchReportReply> ReportMatchResultAsync(FrameSyncMatchResult req) => throw new NotSupportedException();
    }
}
