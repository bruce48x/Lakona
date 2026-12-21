using System.Buffers.Binary;
using Lakona.Rpc.Core;
using Lakona.Rpc.Transport.WebSocket;

namespace Lakona.Rpc.Transport.Tests;

public sealed class UnityWebSocketTests
{
    [Theory]
    [InlineData("wss://example.org:443/ws?q=a%2Fb", "wss://example.org/ws?q=a%2Fb")]
    [InlineData("ws://example.org:20000/ws", "ws://example.org:20000/ws")]
    public async Task Only_open_completes_connection_and_binary_frames_keep_the_existing_wire_format(string url, string expected)
    {
        await using var client = new Socket(url);
        var connecting = client.ConnectAsync();
        Assert.Equal(expected, client.OpenedUrl);
        Assert.False(client.IsConnected);
        Assert.False(connecting.IsCompleted);
        client.Open();
        await connecting;
        await client.ConnectAsync();
        Assert.Equal(1, client.Opens);
        Assert.True(client.IsConnected);

        byte[] data = [255, 0, 12, 2];
        await client.SendFrameAsync(data.AsMemory(1, 2));
        Assert.Equal(new byte[] { 0, 0, 0, 2, 0, 12 }, client.LastSend);

        var receive = client.ReceiveFrameAsync();
        client.Binary([0, 0]);
        Assert.False(receive.IsCompleted);
        client.Binary([0, 2, 0, 12, 0, 0, 0, 1, 255]);
        using var first = await receive;
        Assert.Equal(new byte[] { 0, 12 }, first.ToArray());
        client.Fail();
        using var second = await client.ReceiveFrameAsync();
        Assert.Equal(new byte[] { 255 }, second.ToArray());
        await Assert.ThrowsAsync<IOException>(() => client.ReceiveFrameAsync().AsTask());
    }

    [Fact]
    public async Task Cancel_connect_releases_immediately_without_close_callback_and_ignores_late_open()
    {
        await using var client = new Socket();
        using var cts = new CancellationTokenSource();
        var connecting = client.ConnectAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.AsTask());
        client.Open();
        client.Binary([0, 0, 0, 1, 12]);
        client.Fail();
        await client.DisposeAsync();
        Assert.False(client.IsConnected);
        Assert.Equal(1, client.Releases);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.ReceiveFrameAsync().AsTask());
    }

    [Fact]
    public async Task Early_failure_or_disposal_ends_open_and_only_releases_once()
    {
        await using var failed = new Socket();
        var opening = failed.ConnectAsync();
        failed.Fail();
        var error = await Assert.ThrowsAsync<IOException>(() => opening.AsTask());
        Assert.Equal("socket error", error.Message);
        Assert.Equal(1, failed.Releases);

        await using var disposed = new Socket();
        var interrupted = disposed.ConnectAsync();
        await disposed.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => interrupted.AsTask());
        Assert.Equal(1, disposed.Releases);
    }

    [Fact]
    public async Task Cancel_read_preserves_partial_frame_and_disposal_wakes_pending_read()
    {
        await using var client = new Socket();
        await client.Start();
        using var cts = new CancellationTokenSource();
        var receive = client.ReceiveFrameAsync(cts.Token);
        client.Binary([0, 0, 0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReceiveFrameAsync().AsTask());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive.AsTask());
        client.Binary([1, 42]);
        using var frame = await client.ReceiveFrameAsync();
        var pending = client.ReceiveFrameAsync();
        await client.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pending.AsTask());
        Assert.Equal(42, frame[0]);
        Assert.Equal(1, client.Releases);
    }

    [Fact]
    public async Task Invalid_length_and_rejected_send_fail_the_connection()
    {
        await using var invalid = new Socket();
        await invalid.Start();
        var pending = invalid.ReceiveFrameAsync();
        var prefix = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(prefix, uint.MaxValue);
        invalid.Binary(prefix);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.AsTask());
        Assert.False(invalid.IsConnected);

        await using var sender = new Socket { RejectWrites = true };
        await sender.Start();
        var read = sender.ReceiveFrameAsync();
        await Assert.ThrowsAsync<IOException>(() => sender.SendFrameAsync(new byte[] { 1 }).AsTask());
        await Assert.ThrowsAsync<IOException>(() => read.AsTask());
        Assert.False(sender.IsConnected);
        Assert.Equal(1, sender.Releases);
    }

    [Fact]
    public async Task Overflow_terminates_instead_of_silently_discarding_frames()
    {
        await using var client = new Socket();
        await client.Start();
        for (int i = 0; i < 4097; i++) client.Binary([0, 0, 0, 1, 42]);
        Assert.False(client.IsConnected);
        Assert.Equal(1, client.Releases);
        for (int i = 0; i < 4096; i++)
        {
            using var next = await client.ReceiveFrameAsync();
            Assert.Equal(42, next[0]);
        }
        await Assert.ThrowsAsync<IOException>(() => client.ReceiveFrameAsync().AsTask());
    }

    private sealed class Socket(string url = "wss://example.org/ws")
        : UnityWsClient(new Uri(url), SynchronizationContext.Current!)
    {
        public string? OpenedUrl;
        public int Opens, Releases;
        public byte[]? LastSend;
        public bool RejectWrites;
        public void Open() => OnOpen();
        public void Binary(byte[] bytes) => OnBinary(bytes);
        public void Fail() => Stop(new IOException("socket error"));
        public async ValueTask Start()
        {
            var connecting = ConnectAsync();
            Open();
            await connecting;
        }
        protected override void OpenSocket(string address) { Opens++; OpenedUrl = address; }
        protected override void SendBinary(byte[] buffer, int offset, int count)
        {
            if (RejectWrites) throw new IOException("rejected");
            LastSend = buffer.AsSpan(offset, count).ToArray();
        }
        protected override void ReleaseSocket() => Releases++;
    }
}
