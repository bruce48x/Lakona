#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Client.Generated;
using Lakona.Game.Client.Sessions;
using Shared.Interfaces;

namespace Game.Unity.MMO.Client.Rpc
{
    public sealed class MmoNetworkSession : IAsyncDisposable, IWorldCallback
    {
        private readonly object _gate = new object();
        private LakonaGameClient? _client;
        private IWorldService? _world;
        private IWorldCallback? _callback;
        private Task? _shutdown;

        private bool CanSend => _world != null && _client?.IsConnected == true &&
            _client.Snapshot.Phase == ClientSessionPhase.Active;

        public bool IsConnected { get { lock (_gate) return CanSend; } }

        public bool RequiresLogin
        {
            get
            {
                lock (_gate)
                    return _world != null && _client?.Snapshot.Phase is ClientSessionPhase.ConnectionFailed
                        or ClientSessionPhase.RefreshRequired or ClientSessionPhase.StateLost or ClientSessionPhase.Terminated;
            }
        }

        void IWorldCallback.OnWorldSnapshot(WorldSnapshot snapshot)
        {
            lock (_gate) _callback?.OnWorldSnapshot(snapshot);
        }

        public async Task<EnterWorldReply> ConnectAndEnterAsync(
            string host,
            int port,
            string path,
            string characterName,
            IWorldCallback callback,
            CancellationToken cancellationToken)
        {
            LakonaGameClient client;
            lock (_gate)
            {
                if (_shutdown != null) throw new ObjectDisposedException(nameof(MmoNetworkSession));
                if (_client != null) throw new InvalidOperationException("Create a new session for each login.");
                client = _client = new LakonaGameClient(WebSocketClientFactory.CreateOptions(host, port, path), this);
            }
            try
            {
                await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate) if (_client != client) throw new OperationCanceledException();
                var world = client.Api.Shared.World;
                var reply = await world.EnterWorldAsync(new EnterWorldRequest { CharacterName = characterName }).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_client != client) throw new OperationCanceledException();
                    if (reply.Code == 0)
                    {
                        _world = world;
                        _callback = callback;
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return reply;
            }
            catch
            {
                await DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask SubmitAsync(CharacterCommand command)
        {
            IWorldService? world;
            lock (_gate) world = CanSend ? _world : null;
            return world is null ? default : world.SubmitCommandAsync(command);
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_shutdown != null) return new ValueTask(_shutdown);
                var world = CanSend ? _world : null;
                var client = _client;
                _world = null;
                _client = null;
                _callback = null;
                return new ValueTask(_shutdown = ReleaseAsync(client, world));
            }
        }

        private static async Task ReleaseAsync(LakonaGameClient? client, IWorldService? world)
        {
            if (world != null)
            {
                try { await world.LeaveWorldAsync(new LeaveWorldRequest()).ConfigureAwait(false); }
                catch (Exception) { /* Session expiry removes the character if the connection was lost. */ }
            }
            if (client != null) await client.DisposeAsync().ConfigureAwait(false);
        }
    }
}
