using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.Tcp
{
    internal sealed class TcpPipeFraming : IAsyncDisposable
    {
        private readonly int _maxFrameSize;
        private readonly Stream _stream;
        private readonly object _gate = new object();
        private Exception? _terminal;
        private int _active;
        private TaskCompletionSource<bool>? _drained;
        private readonly PipeReader _reader;
        private readonly PipeWriter _writer;

        public TcpPipeFraming(Stream stream, int maxFrameSize)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _maxFrameSize = maxFrameSize;
            _reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
            _writer = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
        }

        public bool IsOpen => Volatile.Read(ref _terminal) is null;

        public void ThrowIfClosed()
        {
            var reason = Volatile.Read(ref _terminal);
            if (reason is not null)
                throw new IOException("The TCP connection has ended.", reason);
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            LengthPrefix.ValidateFrameLength(frame.Length, _maxFrameSize);
            // A pre-cancelled send must not leave even the length in the shared writer.
            ct.ThrowIfCancellationRequested();
            Enter();
            try
            {
                BinaryPrimitives.WriteUInt32BigEndian(_writer.GetSpan(sizeof(uint)), (uint)frame.Length);
                _writer.Advance(sizeof(uint));
                if (!frame.IsEmpty)
                    _writer.Write(frame.Span);

                var result = await _writer.FlushAsync(ct).ConfigureAwait(false);
                if (result.IsCanceled)
                    throw new OperationCanceledException(ct);
                if (result.IsCompleted)
                    throw new IOException("The TCP writer completed during a frame.");
            }
            catch (Exception error)
            {
                // Flush may have sent a prefix and retained the rest. Close admission
                // before the serialized sender is allowed to advance to the next item.
                Terminate(error);
                throw;
            }
            finally
            {
                Leave();
            }
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct)
        {
            Enter();
            try
            {
                while (true)
                {
                    var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
                    var buffer = result.Buffer;
                    var remaining = buffer;
                    if (result.IsCanceled)
                    {
                        _reader.AdvanceTo(buffer.Start, buffer.Start);
                        throw new OperationCanceledException(ct);
                    }

                    if (LengthPrefix.TryUnpack(ref remaining, out var payload, _maxFrameSize))
                    {
                        var frame = CopyPayload(payload);
                        _reader.AdvanceTo(remaining.Start, remaining.Start);
                        return frame;
                    }

                    if (result.IsCompleted)
                    {
                        _reader.AdvanceTo(buffer.End);
                        throw new IOException("Remote closed the connection.");
                    }

                    _reader.AdvanceTo(buffer.Start, buffer.End);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                if (!Terminate(error))
                    ThrowIfClosed();
                throw;
            }
            finally
            {
                Leave();
            }
        }

        private void Enter()
        {
            lock (_gate)
            {
                ThrowIfClosed();
                _active++;
            }
        }

        private void Leave()
        {
            lock (_gate)
            {
                if (--_active == 0)
                    _drained?.TrySetResult(true);
            }
        }

        private bool Terminate(Exception cause)
        {
            lock (_gate)
            {
                if (_terminal is not null)
                    return false;
                Volatile.Write(ref _terminal, cause);
            }

            // Wake the other direction without completing a pipe still in use.
            try { _stream.Dispose(); }
            catch (IOException) { /* Preserve the first I/O failure. */ }
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            Terminate(new ObjectDisposedException(nameof(TcpPipeFraming)));
            Task? draining = null;
            lock (_gate)
            {
                if (_active != 0)
                {
                    _drained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    draining = _drained.Task;
                }
            }

            if (draining is not null)
                await draining.ConfigureAwait(false);

            try
            {
                await _reader.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                // Never try to flush a partially sent frame again during cleanup.
                await _writer.CompleteAsync(_terminal).ConfigureAwait(false);
            }
        }

        private static TransportFrame CopyPayload(in ReadOnlySequence<byte> payload)
        {
            if (payload.IsEmpty)
                return TransportFrame.Empty;

            using var writer = new PooledFrameBufferWriter(checked((int)payload.Length));
            foreach (var segment in payload)
            {
                segment.Span.CopyTo(writer.GetSpan(segment.Length));
                writer.Advance(segment.Length);
            }

            return writer.DetachFrame();
        }
    }
}
