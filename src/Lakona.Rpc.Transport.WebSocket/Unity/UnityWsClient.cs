#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.WebSocket
{
    // UnityWebSocket callbacks and all mutable state belong to the player loop.
    // A worker may initiate an operation, but must never enter JavaScript directly.
    internal abstract class UnityWsClient : ITransport
    {
        private readonly Uri _uri;
        private readonly PlayerThread _player;
        private readonly LengthPrefixedFrameAccumulator _input = new LengthPrefixedFrameAccumulator();
        private readonly Queue<TransportFrame> _frames = new Queue<TransportFrame>();
        private int _queuedBytes;
        private TaskCompletionSource<bool>? _opening;
        private TaskCompletionSource<bool>? _reading;
        private Exception? _terminal;
        private volatile bool _open;
        private bool _disposed;

        protected UnityWsClient(Uri uri, SynchronizationContext player)
        {
            _uri = uri;
            _player = new PlayerThread(player);
        }

        public bool IsConnected => _open;
        protected abstract void OpenSocket(string url);
        protected abstract void SendBinary(byte[] buffer, int offset, int count);
        protected abstract void ReleaseSocket();

        public async ValueTask ConnectAsync(CancellationToken ct = default)
        {
            await _player;
            if (_open) return;
            if (_terminal != null) ThrowIfStopped();
            if (_opening != null) throw new InvalidOperationException("Already connecting.");
            ct.ThrowIfCancellationRequested();
            if (!_uri.IsAbsoluteUri || (_uri.Scheme != "ws" && _uri.Scheme != "wss") ||
                _uri.Fragment.Length != 0 || _uri.UserInfo.Length != 0)
                throw new ArgumentException("Expected an absolute ws or wss URL without credentials or a fragment.");

            var opening = _opening = new TaskCompletionSource<bool>();
            try
            {
                // AbsoluteUri omits default ports and retains escaped paths and queries.
                OpenSocket(_uri.AbsoluteUri);
                using var registration = ct.Register(() => opening.TrySetCanceled(ct));
                await opening.Task;
                ct.ThrowIfCancellationRequested();
                ThrowIfStopped();
            }
            catch (Exception error)
            {
                Stop(error);
                throw;
            }
            finally { _opening = null; }
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            await _player;
            ThrowIfStopped();
            ct.ThrowIfCancellationRequested();
            using var packed = LengthPrefix.Pack(frame.Span);
            if (!MemoryMarshal.TryGetArray(packed.Memory, out var bytes))
                throw new InvalidOperationException("Expected an array-backed WebSocket frame.");
            try
            {
                SendBinary(bytes.Array!, bytes.Offset, bytes.Count);
            }
            catch (Exception error)
            {
                Stop(error);
                throw;
            }
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            await _player;
            if (_reading != null) throw new InvalidOperationException("Only one receive may be active.");
            if (_frames.Count == 0)
            {
                ThrowIfStopped();
                ct.ThrowIfCancellationRequested();
                var reading = _reading = new TaskCompletionSource<bool>();
                try
                {
                    using var registration = ct.Register(() => reading.TrySetCanceled(ct));
                    await reading.Task;
                }
                finally { _reading = null; }
            }
            // A peer can close after delivering data but before this continuation runs.
            if (_frames.Count == 0) ThrowIfStopped();
            var frame = _frames.Dequeue();
            _queuedBytes -= frame.Length + sizeof(uint);
            return frame;
        }

        protected void OnOpen()
        {
            if (_terminal != null || _opening == null) return;
            _open = true;
            _opening.TrySetResult(true);
        }

        protected void OnBinary(ReadOnlySpan<byte> data)
        {
            if (!_open) return;
            try
            {
                while (!data.IsEmpty)
                {
                    int available = RpcProtocolLimits.DefaultMaxLengthPrefixedFrameSize - _queuedBytes - _input.Count;
                    if (available == 0) throw new IOException("Unity WebSocket receive byte limit exceeded.");
                    int take = Math.Min(data.Length, available);
                    _input.Append(data.Slice(0, take));
                    data = data.Slice(take);
                    while (_input.TryReadFrame(out var frame))
                    {
                        if (frame.IsEmpty || _frames.Count >= 4096)
                        {
                            frame.Dispose();
                            throw new IOException("Empty frame or Unity WebSocket receive queue full.");
                        }
                        _frames.Enqueue(frame);
                        _queuedBytes += frame.Length + sizeof(uint);
                    }
                }
            }
            catch (Exception error)
            {
                Stop(error);
                return;
            }
            // Complete outside the decoder: a continuation can immediately read again.
            if (_frames.Count != 0) _reading?.TrySetResult(true);
        }

        protected void Stop(Exception error)
        {
            if (_terminal != null) return;
            _terminal = error;
            _open = false;
            _input.Clear();
            try { ReleaseSocket(); }
            finally
            {
                _opening?.TrySetResult(true);
                _reading?.TrySetResult(true);
            }
        }

        private void ThrowIfStopped()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(WsTransport));
            if (_terminal != null) throw _terminal;
            if (!_open) throw new InvalidOperationException("Not connected.");
        }

        public async ValueTask DisposeAsync()
        {
            await _player;
            if (_disposed) return;
            _disposed = true;
            while (_frames.Count != 0) _frames.Dequeue().Dispose();
            _queuedBytes = 0;
            Stop(new ObjectDisposedException(nameof(WsTransport)));
        }

        private readonly struct PlayerThread : INotifyCompletion
        {
            private readonly SynchronizationContext _context;
            public PlayerThread(SynchronizationContext context) => _context = context;
            public PlayerThread GetAwaiter() => this;
            public bool IsCompleted => SynchronizationContext.Current == _context;
            public void OnCompleted(Action continuation) => _context.Post(state => ((Action)state!)(), continuation);
            public void GetResult() { }
        }
    }
}
