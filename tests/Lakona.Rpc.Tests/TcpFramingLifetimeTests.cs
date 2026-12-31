namespace Lakona.Rpc.Tests;

public sealed class TcpFramingLifetimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disposal_waits_for_the_last_active_direction(bool readExitsFirst)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var stream = new GatedStream();
        var framing = new TcpFramingFixture(stream, 64);
        var read = framing.ReceiveAsync();
        var write = framing.SendAsync(new byte[] { 1 });
        try
        {
            await stream.BothStarted.WaitAsync(ct);
            var disposal = framing.DisposeAsync().AsTask();
            await stream.Closed.Task.WaitAsync(ct);
            Assert.False(disposal.IsCompleted);

            if (readExitsFirst)
                stream.EndRead();
            else
                stream.FailWrite();

            Task first = readExitsFirst ? read : write;
            Task last = readExitsFirst ? write : read;
            await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(ct));
            Assert.False(last.IsCompleted);
            Assert.False(disposal.IsCompleted);

            stream.ReleaseBoth();
            await Assert.ThrowsAsync<IOException>(() => last.WaitAsync(ct));
            await disposal.WaitAsync(ct);
            Assert.Equal(1, stream.Writes);
        }
        finally
        {
            stream.ReleaseBoth();
        }
    }

    [Fact]
    public async Task Failed_write_remains_the_terminal_cause_and_cleanup_does_not_resend_it()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var stream = new GatedStream { FailClose = true };
        var framing = new TcpFramingFixture(stream, 64);
        var read = framing.ReceiveAsync();
        var write = framing.SendAsync(new byte[] { 1 });
        try
        {
            await stream.BothStarted.WaitAsync(ct);
            stream.FailWrite();
            Assert.Same(stream.WriteError, await Assert.ThrowsAsync<IOException>(() => write.WaitAsync(ct)));
            await stream.Closed.Task.WaitAsync(ct);

            var rejected = await Assert.ThrowsAsync<IOException>(() => framing.SendAsync(new byte[] { 2 }).WaitAsync(ct));
            Assert.Same(stream.WriteError, rejected.InnerException);
            var disposal = framing.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            stream.EndRead();
            var ended = await Assert.ThrowsAsync<IOException>(() => read.WaitAsync(ct));
            Assert.Same(stream.WriteError, ended.InnerException);
            await disposal.WaitAsync(ct);
            Assert.Equal(1, stream.Writes);
        }
        finally
        {
            stream.ReleaseBoth();
        }
    }

    // Closing the stream signals abort. Each in-flight operation returns only
    // when the test permits it, independently of the other direction.
    private sealed class GatedStream : MemoryStream
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _writing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _write = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public Task BothStarted => Task.WhenAll(_reading.Task, _writing.Task);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IOException WriteError { get; } = new("Interrupted frame write");
        public bool FailClose { get; init; }
        public int Writes => Volatile.Read(ref _writes);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            return new ValueTask<int>(_read.Task);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writes);
            _writing.TrySetResult();
            return new ValueTask(_write.Task);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Closed.TrySetResult() && FailClose)
                throw new IOException("Secondary close failure");
        }

        public void EndRead() => _read.TrySetResult(0);
        public void FailWrite() => _write.TrySetException(WriteError);
        public void ReleaseBoth()
        {
            EndRead();
            FailWrite();
        }
    }
}
