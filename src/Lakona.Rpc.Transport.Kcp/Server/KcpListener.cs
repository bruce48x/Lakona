using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Lakona.Rpc.Core;

namespace Lakona.Rpc.Transport.Kcp
{
    public sealed class KcpListener : IAsyncDisposable
    {
        private const int MaxDatagramSize = 2048;

        private readonly Channel<KcpAcceptResult> _accepted;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<KcpSessionKey, KcpServerTransport> _sessions = new();
        private readonly Socket _socket;
        private readonly KcpTransportOptions _options;
        private readonly Task _receiveLoop;
        private readonly int _maxPendingAcceptedConnections;
        private int _pendingAcceptedConnections;

        public KcpListener(int port)
            : this(port, "127.0.0.1")
        {
        }

        public KcpListener(int port, string host)
            : this(port, host, RpcConnectionAdmissionDefaults.MaxPendingAcceptedConnections)
        {
        }

        public KcpListener(int port, string host, int maxPendingAcceptedConnections)
            : this(ResolveEndPoint(host, port), maxPendingAcceptedConnections)
        {
        }

        public KcpListener(int port, int maxPendingAcceptedConnections)
            : this(port, "127.0.0.1", maxPendingAcceptedConnections)
        {
        }

        public KcpListener(IPEndPoint endPoint)
            : this(endPoint, RpcConnectionAdmissionDefaults.MaxPendingAcceptedConnections)
        {
        }

        public KcpListener(int port, KcpTransportOptions options)
            : this(port, "127.0.0.1", RpcConnectionAdmissionDefaults.MaxPendingAcceptedConnections, options)
        {
        }

        public KcpListener(int port, string host, int maxPendingAcceptedConnections, KcpTransportOptions options)
            : this(ResolveEndPoint(host, port), maxPendingAcceptedConnections, options)
        {
        }

        public KcpListener(IPEndPoint endPoint, int maxPendingAcceptedConnections)
            : this(endPoint, maxPendingAcceptedConnections, new KcpTransportOptions())
        {
        }

        public KcpListener(IPEndPoint endPoint, int maxPendingAcceptedConnections, KcpTransportOptions options)
        {
            _options = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
            if (endPoint is null)
                throw new ArgumentNullException(nameof(endPoint));
            if (maxPendingAcceptedConnections <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(maxPendingAcceptedConnections),
                    "Pending accepted connection limit must be positive.");

            _maxPendingAcceptedConnections = maxPendingAcceptedConnections;
            _accepted = Channel.CreateBounded<KcpAcceptResult>(new BoundedChannelOptions(maxPendingAcceptedConnections)
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            _socket = new Socket(endPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    // One peer's ICMP Port Unreachable must not reset the shared UDP receive loop.
                    const int SioUdpConnReset = unchecked((int)0x9800000C);
                    _socket.IOControl(SioUdpConnReset, BitConverter.GetBytes(0), null);
                }

                _socket.Bind(endPoint);
                _receiveLoop = Task.Run(ReceiveLoopAsync);
            }
            catch
            {
                _socket.Dispose();
                _cts.Dispose();
                throw;
            }
        }

        private static IPEndPoint ResolveEndPoint(string host, int port)
        {
            if (string.IsNullOrWhiteSpace(host))
                throw new ArgumentException("Host is required.", nameof(host));

            // Literal IP addresses parse directly without touching DNS.
            if (IPAddress.TryParse(host, out var parsed))
                return new IPEndPoint(parsed, port);

            // Resolve DNS hostnames. Prefer IPv4 because the socket is
            // AddressFamily.InterNetwork (UDP socket for KCP).
            IPAddress[] addresses;
            try
            {
                addresses = Dns.GetHostAddresses(host);
            }
            catch (SocketException ex)
            {
                throw new InvalidOperationException(
                    $"Failed to resolve host '{host}': {ex.Message}", ex);
            }

            if (addresses.Length == 0)
                throw new InvalidOperationException(
                    $"No IP addresses found for host '{host}'.");

            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                          ?? addresses[0];
            return new IPEndPoint(address, port);
        }

        public EndPoint? LocalEndPoint => _socket.LocalEndPoint;

        public async ValueTask<KcpAcceptResult> AcceptAsync(CancellationToken ct = default)
        {
            while (true)
            {
                KcpAcceptResult accepted;
                try
                {
                    accepted = await _accepted.Reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (ChannelClosedException exception) when (exception.InnerException is not null)
                {
                    ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                    throw;
                }

                ReleasePendingSlot();
                if (accepted.Transport.IsConnected)
                    return accepted;

                await accepted.Transport.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _accepted.Writer.TryComplete();
            _socket.Dispose();

            try
            {
                await _receiveLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            while (_accepted.Reader.TryRead(out _))
                ReleasePendingSlot();

            var sessions = _sessions.Values.Distinct().ToArray();
            _sessions.Clear();
            foreach (var transport in sessions)
                await transport.DisposeAsync().ConfigureAwait(false);

            _cts.Dispose();
        }

        private async Task ReceiveLoopAsync()
        {
            Exception? failure = null;
            try
            {
                // A truncated receive fills the extra byte, leaving an exact-limit datagram distinguishable.
                var buffer = new byte[MaxDatagramSize + 1];
                EndPoint any = new IPEndPoint(
                    _socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                var localPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;

                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received;
                    try
                    {
#if NET8_0_OR_GREATER
                        received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
#else
                        received = await _socket.ReceiveFromAsync(new ArraySegment<byte>(buffer), SocketFlags.None, any).ConfigureAwait(false);
#endif
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException) when (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (SocketException exception) when (exception.SocketErrorCode == SocketError.MessageSize)
                    {
                        continue;
                    }
                    if (received.ReceivedBytes > MaxDatagramSize)
                        continue;
                    if (received.RemoteEndPoint is not IPEndPoint remoteEndPoint)
                        continue;

                    var packet = buffer.AsMemory(0, received.ReceivedBytes);
                    if (!KcpHandshake.TryParseRequest(packet.Span, out var conv))
                    {
                        if (!KcpPacket.TryReadConversationId(packet.Span, out conv))
                            continue;

                        var key = new KcpSessionKey(remoteEndPoint, conv);
                        if (_sessions.TryGetValue(key, out var existingSession))
                        {
                            try
                            {
                                existingSession.ProcessDatagram(packet.Span);
                            }
                            catch when (!_cts.IsCancellationRequested)
                            {
                                await DisposeSessionAsync(key).ConfigureAwait(false);
                            }
                        }

                        continue;
                    }

                    var handshakeKey = new KcpSessionKey(remoteEndPoint, conv);
                    if (_sessions.TryGetValue(handshakeKey, out _))
                    {
                        var ack = KcpHandshake.CreateAck(conv, localPort);
#if NET8_0_OR_GREATER
                        await _socket.SendToAsync(ack, SocketFlags.None, remoteEndPoint, _cts.Token).ConfigureAwait(false);
#else
                        await _socket.SendToAsync(new ArraySegment<byte>(ack), SocketFlags.None, remoteEndPoint).ConfigureAwait(false);
#endif
                        continue;
                    }

                    if (!TryAcquirePendingSlot())
                    {
                        var reject = KcpHandshake.CreateReject(conv, KcpHandshakeRejectionReason.ServerBusy);
#if NET8_0_OR_GREATER
                        await _socket.SendToAsync(reject, SocketFlags.None, remoteEndPoint, _cts.Token).ConfigureAwait(false);
#else
                        await _socket.SendToAsync(new ArraySegment<byte>(reject), SocketFlags.None, remoteEndPoint).ConfigureAwait(false);
#endif
                        continue;
                    }

                    KcpServerTransport? transport = null;
                    try
                    {
                        transport = new KcpServerTransport(
                            _socket,
                            remoteEndPoint,
                            conv,
                            onDispose: () => _sessions.TryRemove(handshakeKey, out _),
                            options: _options);
                        await transport.ConnectAsync(_cts.Token).ConfigureAwait(false);
                        var sessionAck = KcpHandshake.CreateAck(conv, localPort);
#if NET8_0_OR_GREATER
                        await _socket.SendToAsync(sessionAck, SocketFlags.None, remoteEndPoint, _cts.Token).ConfigureAwait(false);
#else
                        await _socket.SendToAsync(new ArraySegment<byte>(sessionAck), SocketFlags.None, remoteEndPoint).ConfigureAwait(false);
#endif

                        _sessions[handshakeKey] = transport;
                        if (!_accepted.Writer.TryWrite(new KcpAcceptResult(transport, remoteEndPoint, conv, localPort)))
                        {
                            ReleasePendingSlot();
                            _sessions.TryRemove(handshakeKey, out _);
                            await transport.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        ReleasePendingSlot();
                        if (transport is not null)
                            await transport.DisposeAsync().ConfigureAwait(false);

                        if (_cts.IsCancellationRequested)
                            break;
                    }

                    continue;
                }
            }
            catch (Exception exception) when (!_cts.IsCancellationRequested)
            {
                failure = exception;
            }
            finally
            {
                _accepted.Writer.TryComplete(failure);
            }
        }

        private bool TryAcquirePendingSlot()
        {
            while (true)
            {
                var current = Volatile.Read(ref _pendingAcceptedConnections);
                if (current >= _maxPendingAcceptedConnections)
                    return false;

                if (Interlocked.CompareExchange(ref _pendingAcceptedConnections, current + 1, current) == current)
                    return true;
            }
        }

        private void ReleasePendingSlot()
        {
            Interlocked.Decrement(ref _pendingAcceptedConnections);
        }

        private async ValueTask DisposeSessionAsync(KcpSessionKey key)
        {
            if (_sessions.TryRemove(key, out var transport))
                await transport.DisposeAsync().ConfigureAwait(false);
        }

        private readonly struct KcpSessionKey : IEquatable<KcpSessionKey>
        {
            public KcpSessionKey(IPEndPoint endPoint, uint conversationId)
            {
                Address = endPoint.Address;
                Port = endPoint.Port;
                ConversationId = conversationId;
            }

            public IPAddress Address { get; }

            public int Port { get; }

            public uint ConversationId { get; }

            public bool Equals(KcpSessionKey other) =>
                Address.Equals(other.Address)
                && Port == other.Port
                && ConversationId == other.ConversationId;

            public override bool Equals(object? obj) =>
                obj is KcpSessionKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(Address, Port, ConversationId);
        }
    }
}
