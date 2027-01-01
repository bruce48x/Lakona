using BusinessLogic.Tests;
using Game.Unity.MMO.Client.Rpc;
using Lakona.Game.Client.Sessions;
using Shared.Interfaces;
using Xunit;

namespace BusinessLogic.Tests
{
    public sealed class NetworkSessionTests
    {
        [Fact]
        public async Task Input_requires_admission_and_a_live_active_session()
        {
            await using var session = new MmoNetworkSession();
            var peer = new Peer();
            await peer.Login(session);
            Assert.True(session.IsConnected);
            peer.Connected = false;
            Assert.False(session.IsConnected);
            Assert.False(session.RequiresLogin);
            await session.SubmitAsync(new CharacterCommand());
            peer.Phase = ClientSessionPhase.Ready;
            peer.Connected = true;
            Assert.False(session.IsConnected);
            await session.SubmitAsync(new CharacterCommand());
            peer.Phase = ClientSessionPhase.Active;
            Assert.True(session.IsConnected);
            await session.SubmitAsync(new CharacterCommand());
            Assert.Equal(1, peer.Commands);
            peer.Phase = ClientSessionPhase.Terminated;
            Assert.True(session.RequiresLogin);
            Assert.False(session.IsConnected);
            await session.DisposeAsync();
            Assert.Equal(0, peer.Leaves);
        }

        [Fact]
        public async Task Rejection_never_enables_input_or_sends_a_leave()
        {
            var session = new MmoNetworkSession();
            var peer = new Peer { Code = 2 };
            var reply = await peer.Login(session);
            Assert.Equal(2, reply.Code);
            Assert.False(session.IsConnected);
            await session.SubmitAsync(new CharacterCommand());
            await session.DisposeAsync();
            Assert.Equal((0, 0, 1), (peer.Commands, peer.Leaves, peer.Disposals));
        }

        [Fact]
        public async Task Disposing_during_entry_fences_a_late_success_and_old_callbacks()
        {
            var session = new MmoNetworkSession();
            var peer = new Peer { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var entering = peer.Login(session);
            await session.DisposeAsync();
            peer.Pending.SetResult(new EnterWorldReply());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => entering);
            peer.Callback!.OnWorldSnapshot(new WorldSnapshot());
            await session.DisposeAsync();
            Assert.False(session.IsConnected);
            Assert.Equal((0, 1), (peer.Snapshots, peer.Disposals));
        }
    }

    internal sealed class Peer : IWorldService, IWorldCallback
    {
        internal static readonly AsyncLocal<Peer> Current = new();
        internal ClientSessionPhase Phase = ClientSessionPhase.Active;
        internal bool Connected = true;
        internal int Commands, Leaves, Disposals, Code, Snapshots;
        internal IWorldCallback? Callback;
        internal TaskCompletionSource<EnterWorldReply>? Pending;
        public Peer Shared => this;
        public IWorldService World => this;
        public Task<EnterWorldReply> Login(MmoNetworkSession session)
        {
            Current.Value = this;
            return session.ConnectAndEnterAsync("localhost", 1234, "/ws", "hero", this, TestContext.Current.CancellationToken);
        }
        public ValueTask<EnterWorldReply> EnterWorldAsync(EnterWorldRequest request) =>
            Pending != null ? new(Pending.Task) : new(new EnterWorldReply { Code = Code });
        public ValueTask SubmitCommandAsync(CharacterCommand request) { Commands++; return default; }
        public ValueTask LeaveWorldAsync(LeaveWorldRequest request) { Leaves++; return default; }
        public void OnWorldSnapshot(WorldSnapshot snapshot) => Snapshots++;
    }
}

namespace Game.Unity.MMO.Client.Rpc
{
    internal static class WebSocketClientFactory
    {
        public static Peer CreateOptions(string host, int port, string path) => Peer.Current.Value!;
    }
}

namespace Client.Generated
{
    // Exercise the Unity wrapper with independently controlled network and session state.
    internal sealed class LakonaGameClient
    {
        public Peer Api { get; }
        public bool IsConnected => Api.Connected;
        public ClientSessionSnapshot Snapshot => new(Api.Phase, "session", 0);
        public LakonaGameClient(Peer peer, IWorldCallback callback) { Api = peer; peer.Callback = callback; }
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Api.Disposals++; return default; }
    }
}
