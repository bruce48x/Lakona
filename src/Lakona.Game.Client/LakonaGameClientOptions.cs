using System;
using System.Threading;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Game.Client.ReliablePush;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Client
{
    /// <summary>
    ///     Configuration for a generated <c>LakonaGameClient</c>, including RPC transport
    ///     settings. Game-framework heartbeat policy is supplied by the server handshake.
    /// </summary>
    public sealed class LakonaGameClientOptions
    {
        private readonly RpcClientOptions _rpcOptions;
        private readonly Func<ITransport>? _transportFactory;
        private int _transportCreated;

        public IGameSessionRecoveryScheduler RecoveryScheduler { get; set; }

        /// <summary>Deadline for each transport connection and Game hello, shared by both phases.
        /// Defaults to eight seconds on single-threaded hosts and infinite elsewhere.</summary>
        public TimeSpan ConnectTimeout { get; set; }

        /// <summary>The underlying transport before optional security wrapping.</summary>
        public ITransport Transport => _rpcOptions.Transport;
        /// <summary>The serializer used for business RPC payloads.</summary>
        public IRpcSerializer Serializer => _rpcOptions.Serializer;
        /// <summary>Compression and encryption settings copied to each connection.</summary>
        public TransportSecurityConfig Security => _rpcOptions.Security;
        /// <summary>Optional logger factory used by the Game and RPC runtimes.</summary>
        public ILoggerFactory? LoggerFactory
        {
            get => _rpcOptions.LoggerFactory;
            set => _rpcOptions.LoggerFactory = value;
        }

        internal bool HasTransportFactory => _transportFactory is not null;

        internal RpcClientRuntime CreateRpcClient() => new RpcClientRuntime(_rpcOptions);

        /// <summary>
        ///     Creates single-connection options. Use the factory overload for automatic session recovery.
        /// </summary>
        public LakonaGameClientOptions(ITransport transport, IRpcSerializer serializer)
        {
            var scheduler = RpcClientScheduler.For(transport);
            RecoveryScheduler = new GameSessionRecoveryScheduler(scheduler);
            ConnectTimeout = scheduler.DefaultConnectTimeout;
            // The server handshake owns Game heartbeat policy, including reconnects.
            _rpcOptions = new RpcClientOptions(transport, serializer)
            {
                ConnectTimeout = Timeout.InfiniteTimeSpan,
                KeepAlive = RpcKeepAliveOptions.Disabled
            };
        }

        /// <summary>
        /// Creates the first transport immediately to select the scheduler. Each client
        /// constructed from these options claims and owns one fresh factory transport.
        /// </summary>
        public LakonaGameClientOptions(Func<ITransport> transportFactory, IRpcSerializer serializer)
            : this(CreateFirstTransport(transportFactory, serializer), serializer)
        {
            _transportFactory = transportFactory;
            _transportCreated = 0;
        }

        private static ITransport CreateFirstTransport(Func<ITransport> transportFactory, IRpcSerializer serializer)
        {
            if (transportFactory is null) throw new ArgumentNullException(nameof(transportFactory));
            if (serializer is null) throw new ArgumentNullException(nameof(serializer));
            return transportFactory();
        }

        internal ITransport ClaimTransport() =>
            Interlocked.Exchange(ref _transportCreated, 1) == 0
                ? Transport
                : _transportFactory?.Invoke()
                    ?? throw new InvalidOperationException(
                        "Automatic recovery requires LakonaGameClientOptions to be constructed with a transport factory.");

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public LakonaGameClientOptions CreateConnectionGeneration() => CreateConnectionGeneration(ClaimTransport());

        internal LakonaGameClientOptions CreateConnectionGeneration(ITransport transport)
        {
            var generation = new LakonaGameClientOptions(transport, Serializer)
            {
                LoggerFactory = LoggerFactory,
                ReliablePushCursorStore = ReliablePushCursorStore,
                RecoveryScheduler = RecoveryScheduler,
                ConnectTimeout = ConnectTimeout,
            };
            generation.Security.EnableCompression = Security.EnableCompression;
            generation.Security.CompressionThresholdBytes = Security.CompressionThresholdBytes;
            generation.Security.MaxDecodedFrameBytes = Security.MaxDecodedFrameBytes;
            generation.Security.EnableEncryption = Security.EnableEncryption;
            generation.Security.EncryptionKey = Security.EncryptionKey == null
                ? null
                : (byte[])Security.EncryptionKey.Clone();
            generation.Security.EncryptionKeyBase64 = Security.EncryptionKeyBase64;
            return generation;
        }

        /// <summary>
        /// Gets or sets the cursor store shared by replacement RPC clients that
        /// resume the same game session.
        /// </summary>
        public IReliablePushCursorStore? ReliablePushCursorStore { get; set; }

        /// <summary>
        ///     Configures compression or encryption for the client transport.
        /// </summary>
        public LakonaGameClientOptions UseSecurity(Action<TransportSecurityConfig> configure)
        {
            _rpcOptions.UseSecurity(configure);
            return this;
        }
    }
}
