using Microsoft.Extensions.Logging;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Transport.Loopback;

[assembly: RpcGeneratedServicesBinder(typeof(Lakona.Rpc.Tests.TestGeneratedBinder))]

namespace Lakona.Rpc.Tests;

public class RpcServerHostBuilderTests
{
    [Fact]
    public async Task IndependentRequestsDoNotInheritTheActivityThatStartedTheHost()
    {
        LoopbackTransport.CreatePair(out var peer, out var server);
        await server.ConnectAsync();
        using var stopping = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serializer = new JsonRpcSerializer();
        var builder = RpcServerHostBuilder.Create().UseSerializer(serializer)
            .UseAcceptor(new QueueConnectionAcceptor(server, "trace"))
            .ConfigureServices(registry => registry.RegisterSingleton(1, new object())
                .Register<int, string>(1, (_, _, _) => new ValueTask<string>(System.Diagnostics.Activity.Current?.Id ?? "none")));
        Task running;
        using (var startup = new System.Diagnostics.Activity("startup").Start())
        {
            running = builder.Build().RunAsync(stopping.Token).AsTask();
            Assert.Same(startup, System.Diagnostics.Activity.Current);
        }
        try
        {
            await using var client = new RpcClientRuntime(peer, serializer);
            await client.StartAsync(deadline.Token);
            for (var i = 0; i < 2; i++)
            {
                using var caller = new System.Diagnostics.Activity("local request").Start();
                var parent = await client.CallAsync(new RpcMethod<int, string>(1, 1), i, deadline.Token);
                Assert.Equal("none", parent);
                Assert.Same(caller, System.Diagnostics.Activity.Current);
            }
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, "io")]
    [InlineData(true, "io")]
    [InlineData(true, "closed")]
    [InlineData(true, "canceled")]
    public async Task RunAsync_WhenAcceptorFails_CleansUpAndPreservesError(bool ignoreReceiveCancellation, string kind)
    {
        var transport = new BlockingTransport(ignoreReceiveCancellation);
        var acceptor = new FailingConnectionAcceptor(transport)
        {
            Error = kind switch
            {
                "closed" => new System.Threading.Channels.ChannelClosedException(),
                "canceled" => new OperationCanceledException("Unexpected accept cancellation."),
                _ => new IOException("Acceptor failed.")
            }
        };
        var observer = new RecordingSessionLifecycleObserver();
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseSessionLifecycleObserver(observer)
            .UseShutdownTimeout(TimeSpan.FromMilliseconds(100))
            .ConfigureServices(_ => { })
            .Build();
        var run = host.RunAsync(cts.Token).AsTask();
        try
        {
            await transport.ReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            acceptor.Fail.TrySetResult();

            var error = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Same(acceptor.Error, error);
            Assert.Equal(1, transport.DisposeCount);
            await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(observer.DisconnectedContexts);
        }
        finally
        {
            cts.Cancel();
            transport.CompleteReceive();
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("deny")]
    [InlineData("throw")]
    [InlineData("allow")]
    public async Task RunAsync_AdmissionExit_ReleasesTransportAndLeaseExactlyOnce(string outcome)
    {
        var transport = new BlockingTransport();
        var lease = new AdmissionLease();
        var gate = new ControlledAdmissionGate(outcome);
        var observer = new RecordingSessionLifecycleObserver();
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(
                new QueueConnectionAcceptor(transport, "admission")))
            .UseSessionAdmissionGate(new LeaseAdmissionGate(lease))
            .UseSessionAdmissionGate(gate)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build();
        var run = host.RunAsync(cts.Token).AsTask();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (outcome == "allow")
                await transport.ReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            else if (outcome != "cancel")
                await transport.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, transport.DisposeCount);
            Assert.Equal(1, lease.DisposeCount);
            Assert.Equal(outcome == "allow" ? 1 : 0, observer.StartedContexts.Count);
            Assert.Equal(outcome == "allow" ? 1 : 0, observer.DisconnectedContexts.Count);
        }
        finally
        {
            cts.Cancel();
            transport.CompleteReceive();
        }
    }

    [Theory]
    [InlineData("io", false)]
    [InlineData("io", true)]
    [InlineData("independent-cancellation", true)]
    [InlineData("shutdown", false)]
    public async Task Initialization_reports_the_original_failure_after_transport_and_lease_cleanup(
        string kind, bool failDispose)
    {
        var guard = TimeSpan.FromSeconds(5);
        Exception? failure = kind switch
        {
            "io" => new IOException("connection setup failed"),
            "independent-cancellation" => new OperationCanceledException("connection setup canceled independently"),
            _ => null
        };
        var transport = new InitializingTransport(failure, failDispose);
        var lease = new AdmissionLease();
        var releasesAtDisconnect = 0;
        var observer = new RecordingSessionLifecycleObserver((_, _) =>
        {
            releasesAtDisconnect = lease.DisposeCount;
            return default;
        });
        using var stop = new CancellationTokenSource();
        var run = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(transport, "initializing"))
            .UseSessionAdmissionGate(new LeaseAdmissionGate(lease))
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build().RunAsync(stop.Token).AsTask();
        try
        {
            await transport.Connecting.Task.WaitAsync(guard);
            Assert.Single(observer.StartedContexts);
            if (failure is null) stop.Cancel();
            await transport.Disposing.Task.WaitAsync(guard);
            Assert.Equal(0, lease.DisposeCount);
            Assert.Empty(observer.DisconnectedContexts);
        }
        finally
        {
            transport.Release.TrySetResult();
            stop.Cancel();
        }

        await run.WaitAsync(guard);
        var terminal = Assert.Single(observer.DisconnectedContexts);
        Assert.Same(failure, terminal.Error);
        Assert.Same(Assert.Single(observer.StartedContexts), terminal.Context);
        Assert.Equal(1, releasesAtDisconnect);
        Assert.Equal(1, transport.Disposals);
        Assert.Equal(1, lease.DisposeCount);
        Assert.Equal(0, transport.Receives);
    }

    private sealed class InitializingTransport(Exception? failure, bool failDispose) : ITransport
    {
        public TaskCompletionSource Connecting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public int Receives;
        public bool IsConnected => Disposals == 0;

        public async ValueTask ConnectAsync(CancellationToken ct = default)
        {
            Connecting.TrySetResult();
            if (failure is not null) throw failure;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Receives);
            throw new InvalidOperationException("Receive started during initialization.");
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) =>
            throw new InvalidOperationException();

        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            Disposing.TrySetResult();
            await Release.Task;
            if (failDispose) throw new IOException("secondary cleanup failure");
        }
    }

    private sealed class FailingConnectionAcceptor(ITransport transport) : IRpcConnectionAcceptor
    {
        private bool _accepted;
        public string ListenAddress => "test://failing";
        public required Exception Error { get; init; }
        public TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (!_accepted)
            {
                _accepted = true;
                return new RpcAcceptedConnection(transport, "failing");
            }
            await Fail.Task.WaitAsync(ct);
            throw Error;
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class AdmissionLease : IAsyncDisposable
    {
        public int DisposeCount { get; private set; }
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return default;
        }
    }

    private sealed class LeaseAdmissionGate(AdmissionLease lease) : IRpcSessionAdmissionGate
    {
        public ValueTask<RpcSessionAdmissionResult> EvaluateAsync(
            RpcSessionAdmissionContext context, CancellationToken cancellationToken = default) =>
            new ValueTask<RpcSessionAdmissionResult>(RpcSessionAdmissionResult.Allow(lease: lease));
    }

    private sealed class ControlledAdmissionGate(string outcome) : IRpcSessionAdmissionGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<RpcSessionAdmissionResult> EvaluateAsync(
            RpcSessionAdmissionContext context, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            if (outcome == "cancel")
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (outcome == "throw")
                throw new IOException("Admission failed.");
            return outcome == "deny" ? RpcSessionAdmissionResult.Deny("test") : RpcSessionAdmissionResult.Allow();
        }
    }

    [Fact]
    public void UseCommandLine_ParsesPortCompressionAndEncryption()
    {
        var builder = RpcServerHostBuilder.Create()
            .UseCommandLine(["21000", "--compress-threshold", "4096", "--encrypt-key", "AQIDBA=="]);

        Assert.Equal(21000, builder.Port);
        Assert.True(builder.Security.EnableCompression);
        Assert.Equal(4096, builder.Security.CompressionThresholdBytes);
        Assert.True(builder.Security.EnableEncryption);
        Assert.Equal("AQIDBA==", builder.Security.EncryptionKeyBase64);
    }

    [Fact]
    public void UseKeepAlive_SetsBuilderOptions()
    {
        var builder = RpcServerHostBuilder.Create()
            .UseKeepAlive(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));

        Assert.True(builder.KeepAlive.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), builder.KeepAlive.Interval);
        Assert.Equal(TimeSpan.FromSeconds(15), builder.KeepAlive.Timeout);
        Assert.False(builder.KeepAlive.MeasureRtt);
    }

    [Fact]
    public void UseCommandLine_ParsesKeepAliveOptions()
    {
        var builder = RpcServerHostBuilder.Create()
            .UseCommandLine(["--keepalive-interval", "00:00:05", "--keepalive-timeout", "00:00:15"]);

        Assert.True(builder.KeepAlive.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), builder.KeepAlive.Interval);
        Assert.Equal(TimeSpan.FromSeconds(15), builder.KeepAlive.Timeout);
        Assert.False(builder.KeepAlive.MeasureRtt);
    }

    [Fact]
    public void UseLimits_UpdatesBuilderLimits()
    {
        var builder = RpcServerHostBuilder.Create()
            .UseLimits(limits =>
            {
                limits.MaxConcurrentRequestsPerSession = 8;
                limits.MaxQueuedRequestsPerSession = 32;
                limits.MaxPendingAcceptedConnections = 12;
                limits.MaxActiveConnections = 24;
            });

        Assert.Equal(8, builder.Limits.MaxConcurrentRequestsPerSession);
        Assert.Equal(32, builder.Limits.MaxQueuedRequestsPerSession);
        Assert.Equal(12, builder.Limits.MaxPendingAcceptedConnections);
        Assert.Equal(24, builder.Limits.MaxActiveConnections);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void UseShutdownTimeout_RejectsNonPositiveMilliseconds(int milliseconds)
    {
        var builder = RpcServerHostBuilder.Create();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.UseShutdownTimeout(TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Fact]
    public void UseShutdownTimeout_RejectsUnsupportedLargeTimeout()
    {
        var builder = RpcServerHostBuilder.Create();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            builder.UseShutdownTimeout(TimeSpan.MaxValue));
    }

    [Fact]
    public void UseShutdownTimeout_UpdatesBuilderTimeout()
    {
        var timeout = TimeSpan.FromSeconds(7);
        var builder = RpcServerHostBuilder.Create().UseShutdownTimeout(timeout);

        Assert.Equal(timeout, builder.ShutdownTimeout);
    }

    [Fact]
    public void ShutdownTimeout_DefaultsToFifteenSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), RpcServerHostBuilder.Create().ShutdownTimeout);
    }

    [Fact]
    public void PublicLoggingSeam_ExposesOnlyLoggerFactory()
    {
        var publicMethods = typeof(RpcServerHostBuilder).GetMethods();

        Assert.DoesNotContain(publicMethods, method => method.Name == "UseLogger");
        Assert.Single(publicMethods, method => method.Name == nameof(RpcServerHostBuilder.UseLoggerFactory));
    }

    [Fact]
    public async Task RunAsync_RejectsConnectionBeyondActiveLimitBeforeStartingSession()
    {
        var firstTransport = new BlockingTransport();
        var rejectedTransport = new BlockingTransport();
        var observer = new RecordingSessionLifecycleObserver();
        var acceptor = new QueueConnectionAcceptor(
            new RpcAcceptedConnection(firstTransport, "first"),
            new RpcAcceptedConnection(rejectedTransport, "rejected"));
        using var cts = new CancellationTokenSource();

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseLimits(limits => limits.MaxActiveConnections = 1)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build();

        var runTask = host.RunAsync(cts.Token).AsTask();

        await firstTransport.ReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await rejectedTransport.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(observer.StartedContexts);
        Assert.Equal("first", observer.StartedContexts[0].DisplayName);

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RunAsync_ReleasesActiveConnectionSlotBeforeDisconnectedObserver()
    {
        var firstTransport = new BlockingTransport();
        var secondTransport = new BlockingTransport();
        var acceptor = new ChannelConnectionAcceptor();
        var firstDisconnectCompleted = new TaskCompletionSource<(bool TransportDisposed, bool SecondAdmitted)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new RecordingSessionLifecycleObserver(async (context, _) =>
        {
            if (context.DisplayName != "first")
                return;

            var transportDisposed = firstTransport.Disposed.Task.IsCompleted;
            acceptor.Enqueue(new RpcAcceptedConnection(secondTransport, "second"));
            var secondOutcome = await Task.WhenAny(
                secondTransport.ReceiveStarted.Task,
                secondTransport.Disposed.Task).WaitAsync(TimeSpan.FromSeconds(2));
            firstDisconnectCompleted.TrySetResult((
                transportDisposed,
                secondOutcome == secondTransport.ReceiveStarted.Task));
        });
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseLimits(limits => limits.MaxActiveConnections = 1)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build();
        var runTask = host.RunAsync(cts.Token).AsTask();

        acceptor.Enqueue(new RpcAcceptedConnection(firstTransport, "first"));
        await firstTransport.ReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        firstTransport.CompleteReceive();
        var firstDisconnect = await firstDisconnectCompleted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(firstDisconnect.TransportDisposed);
        Assert.True(firstDisconnect.SecondAdmitted);
        Assert.Equal(2, observer.StartedContexts.Count);

        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void Build_WhenServicesConfiguredExplicitly_DoesNotRequireGeneratedBinderDiscovery()
    {
        var builder = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(new NoopConnectionAcceptor()))
            .ConfigureServices(_ => { });

        var host = builder.Build();

        Assert.NotNull(host);
    }

    [Fact]
    public async Task RunAsync_CancelWithNoActiveConnections_CompletesCleanly()
    {
        // Regression: BoundedConnectionAcceptor.DisposeAsync() calls _inner.DisposeAsync(),
        // but the caller also held an "await using var baseAcceptor" — double-Dispose caused
        // ObjectDisposedException on the accepting side (reproduced with KCP server, no clients).
        using var cts = new CancellationTokenSource();
        var acceptorDisposed = 0;
        var acceptor = new TrackingNeverAcceptAcceptor(() => Interlocked.Increment(ref acceptorDisposed));

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .ConfigureServices(_ => { })
            .Build();

        var runTask = host.RunAsync(cts.Token).AsTask();
        await Task.Delay(50); // let RunAsync reach AcceptAsync

        cts.Cancel();

        // Must complete without throwing ObjectDisposedException
        var ex = await Record.ExceptionAsync(() => runTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(ex);

        // The inner acceptor must have been disposed exactly once
        Assert.Equal(1, acceptorDisposed);
    }

    [Fact]
    public async Task RunAsync_LogsListeningAddressWithoutShutdownPrompt()
    {
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(loggerProvider));
        using var cts = new CancellationTokenSource();
        var acceptor = new TrackingNeverAcceptAcceptor(() => { });

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseLoggerFactory(loggerFactory)
            .ConfigureServices(_ => { })
            .Build();

        var runTask = host.RunAsync(cts.Token).AsTask();
        var entry = await loggerProvider.WaitForEntryAsync(
            candidate => candidate.Message.StartsWith("RPC server listening on ", StringComparison.Ordinal),
            cts.Token).WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(typeof(RpcServerHost).FullName, entry.Category);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("RPC server listening on test://tracking.", entry.Message);
    }

    [Fact]
    public async Task RunAsync_LoggerFactoryCreatesDedicatedRequestCategory()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(loggerProvider);
        });
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(serverTransport, "logging-client"))
            .UseLoggerFactory(loggerFactory)
            .ConfigureServices(registry => registry.RegisterRaw(
                1,
                1,
                static (_, _, _, _) => new ValueTask<RpcRawResult>(
                    RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty))))
            .Build();

        await clientTransport.ConnectAsync();
        await serverTransport.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();

        try
        {
            await SendRequestAsync(clientTransport, 1);
            var entry = await loggerProvider.WaitForEntryAsync(
                candidate => candidate.Message.Contains("RPC request received", StringComparison.Ordinal),
                cts.Token).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal("Lakona.Rpc.Server.Request", entry.Category);
            Assert.Equal(LogLevel.Trace, entry.Level);
        }
        finally
        {
            cts.Cancel();
            await clientTransport.DisposeAsync();
            await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task RunAsync_WhenRequestGateThrows_ReturnsInternalErrorAndKeepsSessionUsable()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(loggerProvider));
        using var hostCts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(serverTransport, "gate-failure-client"))
            .UseLoggerFactory(loggerFactory)
            .UseSessionRequestGate(new ThrowOnceRequestGate())
            .ConfigureServices(registry => registry.RegisterRaw(
                1,
                1,
                static (_, _, payload, _) => new ValueTask<RpcRawResult>(RpcRawResult.Ok(payload))))
            .Build();

        await clientTransport.ConnectAsync();
        await serverTransport.ConnectAsync();
        var runTask = host.RunAsync(hostCts.Token).AsTask();
        var client = new Lakona.Rpc.Client.RpcClientRuntime(
            clientTransport,
            new JsonRpcSerializer());
        await client.StartAsync();

        try
        {
            using var callCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var failure = await Assert.ThrowsAsync<RpcException>(() =>
                client.CallRawAsync(1, 1, ReadOnlyMemory<byte>.Empty, callCts.Token).AsTask());
            Assert.Equal((RpcStatus)2, failure.Status);
            Assert.Equal("InternalError", failure.Status.ToString());
            Assert.Equal("RPC server failed to process the request.", failure.ErrorMessage);

            var log = await loggerProvider.WaitForEntryAsync(
                entry => entry.Exception?.Message == "request gate exploded",
                callCts.Token);
            Assert.Equal(LogLevel.Error, log.Level);

            using var response = await client.CallRawAsync(1, 1, ReadOnlyMemory<byte>.Empty);
            Assert.True(response.IsEmpty);
        }
        finally
        {
            await client.DisposeAsync();
            hostCts.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task RunAsync_NotifiesSessionLifecycleObserverOncePerConnection()
    {
        var observer = new RecordingSessionLifecycleObserver();
        var acceptor = new QueueConnectionAcceptor(new EmptyFrameTransport(), "client-a");
        using var cts = new CancellationTokenSource();

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build();

        var runTask = host.RunAsync(cts.Token).AsTask();

        await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        var started = Assert.Single(observer.StartedContexts);
        var disconnected = Assert.Single(observer.DisconnectedContexts);
        Assert.NotEmpty(started.ConnectionId);
        Assert.NotEqual("client-a", started.ConnectionId);
        Assert.Equal("client-a", started.DisplayName);
        Assert.Equal(started.ConnectionId, disconnected.Context.ConnectionId);
        Assert.Null(disconnected.Error);
    }

    [Fact]
    public async Task RunAsync_NaturalDisconnectWaitsForKeepAliveBeforeSessionCleanup()
    {
        var transport = new BlockingFaultingKeepAliveTransport();
        var session = new RpcSession(
            transport,
            new JsonRpcSerializer(),
            registry: new RpcServiceRegistry(),
            connectionId: "keepalive-race-client",
            ownsTransport: true,
            keepAlive: new RpcKeepAliveOptions
            {
                Enabled = true,
                Interval = TimeSpan.FromMilliseconds(10),
                Timeout = TimeSpan.FromSeconds(1)
            });
        Exception? disconnectError = null;
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += error =>
        {
            disconnectError = error;
            disconnected.TrySetResult();
        };
        var ownerTask = RunAndDisposeAsync(session);

        var disposedBeforeKeepAliveCompleted = false;
        var disconnectedBeforeKeepAliveCompleted = false;
        try
        {
            await transport.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            transport.DisconnectNaturally();
            await Task.Delay(200);
            disposedBeforeKeepAliveCompleted = transport.Disposed.Task.IsCompleted;
            disconnectedBeforeKeepAliveCompleted = disconnected.Task.IsCompleted;
        }
        finally
        {
            transport.ReleaseSend();
            await ownerTask.WaitAsync(TimeSpan.FromSeconds(2));
        }

        Assert.False(disposedBeforeKeepAliveCompleted);
        Assert.False(disconnectedBeforeKeepAliveCompleted);
        Assert.True(transport.Disposed.Task.IsCompleted);
        Assert.False(transport.DisposedWhileSending);
        var keepAliveError = Assert.IsType<IOException>(disconnectError);
        Assert.Equal("keepalive send failed", keepAliveError.Message);

        static async Task RunAndDisposeAsync(RpcSession ownedSession)
        {
            try
            {
                await ownedSession.RunAsync();
            }
            finally
            {
                await ownedSession.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseWriteFailure_ClosesOnlyItsConnectionBeforeOtherHandlersFinish(bool overloaded)
    {
        var guard = TimeSpan.FromSeconds(5);
        var serializer = new JsonRpcSerializer();
        LoopbackTransport.CreatePair(out var badPeer, out var badWire);
        LoopbackTransport.CreatePair(out var healthyPeer, out var healthyWire);
        var faulty = new FailFirstResponseTransport(badWire);
        var acceptor = new ChannelConnectionAcceptor();
        var observer = new RecordingSessionLifecycleObserver();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var businessExecutions = 0;
        using var stopping = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(serializer)
            .UseAcceptor(acceptor)
            .UseSessionLifecycleObserver(observer)
            .UseLimits(limits =>
            {
                limits.MaxConcurrentRequestsPerSession = overloaded ? 1 : 2;
                limits.MaxQueuedRequestsPerSession = 0;
            })
            .ConfigureServices(registry =>
            {
                registry.RegisterRaw(1, 1, async (_, _, _, ct) =>
                {
                    entered.SetResult();
                    await release.Task;
                    ct.ThrowIfCancellationRequested();
                    return RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty);
                });
                registry.RegisterRaw(1, 2, (_, _, payload, _) =>
                {
                    Interlocked.Increment(ref businessExecutions);
                    return new ValueTask<RpcRawResult>(RpcRawResult.Ok(payload));
                });
                registry.RegisterRaw(1, 3, (_, _, payload, _) => new ValueTask<RpcRawResult>(RpcRawResult.Ok(payload)));
            })
            .Build();
        await faulty.ConnectAsync();
        await healthyWire.ConnectAsync();
        var run = host.RunAsync(stopping.Token).AsTask();
        await using var bad = new RpcClientRuntime(badPeer, serializer);
        await using var healthy = new RpcClientRuntime(healthyPeer, serializer);
        try
        {
            acceptor.Enqueue(new RpcAcceptedConnection(healthyWire, "healthy"));
            await healthy.StartAsync();
            var echo = new RpcMethod<int, int>(1, 3);
            Assert.Equal(11, await healthy.CallAsync(echo, 11).AsTask().WaitAsync(guard));

            acceptor.Enqueue(new RpcAcceptedConnection(faulty, "bad-write"));
            await bad.StartAsync();
            var sibling = bad.CallRawAsync(1, 1, ReadOnlyMemory<byte>.Empty).AsTask();
            await entered.Task.WaitAsync(guard);
            var triggering = bad.CallRawAsync(1, 2, ReadOnlyMemory<byte>.Empty).AsTask();

            Assert.Equal(overloaded ? RpcStatus.Overloaded : RpcStatus.Ok, await faulty.FirstResponse.Task.WaitAsync(guard));
            // The timeout only bounds the test. Neither call has a cancellation token or deadline.
            await Assert.ThrowsAsync<InvalidOperationException>(() => triggering.WaitAsync(guard));
            await Assert.ThrowsAsync<InvalidOperationException>(() => sibling.WaitAsync(guard));
            Assert.Equal(RpcClientConnectionState.Stopped, bad.ConnectionState);
            Assert.Equal(22, await healthy.CallAsync(echo, 22).AsTask().WaitAsync(guard));
            Assert.False(observer.Disconnected.Task.IsCompleted);

            release.SetResult();
            await observer.Disconnected.Task.WaitAsync(guard);
        }
        finally
        {
            release.TrySetResult();
            stopping.Cancel();
            await run.WaitAsync(guard);
        }
        var disconnected = Assert.Single(observer.DisconnectedContexts, entry => entry.Context.DisplayName == "bad-write");
        Assert.Same(faulty.Error, disconnected.Error);
        Assert.Equal(overloaded ? 0 : 1, businessExecutions);
        Assert.Equal(1, faulty.ResponseWrites);
    }

    private sealed class FailFirstResponseTransport(ITransport inner) : ITransport
    {
        public IOException Error { get; } = new("Injected response write failure.");
        public TaskCompletionSource<RpcStatus> FirstResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _responseWrites;
        public int ResponseWrites => Volatile.Read(ref _responseWrites);
        public bool IsConnected => inner.IsConnected;
        public ValueTask ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default) => inner.ReceiveFrameAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            if (RpcEnvelopeCodec.PeekFrameType(frame.Span) == RpcFrameType.Response &&
                Interlocked.Increment(ref _responseWrites) == 1)
            {
                using var owned = TransportFrame.CopyOf(frame.Span);
                using var response = RpcEnvelopeCodec.DecodeResponse(owned);
                FirstResponse.SetResult(response.Status);
                throw Error;
            }
            return inner.SendFrameAsync(frame, ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectionDoesNotHoldTheNextAdmissionUntilTheResponseFlushes(bool deny)
    {
        LoopbackTransport.CreatePair(out var client, out var peer);
        var blocked = new BlockingSendTransport(peer);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new FirstRequestGate(deny);
        using var stopping = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(blocked, "rejection"))
            .UseLimits(limits => limits.MaxConcurrentRequestsPerSession = 2)
            .UseSessionRequestGate(gate)
            .ConfigureServices(registry => registry.RegisterRaw(1, 2, (_, _, _, _) =>
            {
                entered.TrySetResult();
                return new ValueTask<RpcRawResult>(RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty));
            })).Build();
        await client.ConnectAsync();
        await blocked.ConnectAsync();
        var running = host.RunAsync(stopping.Token).AsTask();
        try
        {
            await SendRequestAsync(client, 1);
            await blocked.SendStarted.Task.WaitAsync(deadline.Token);
            await SendRequestAsync(client, 2, methodId: 2);
            await entered.Task.WaitAsync(deadline.Token);
            Assert.Equal([1, 2], gate.Methods);
            blocked.ReleaseSend();
            using var firstFrame = await client.ReceiveFrameAsync(deadline.Token);
            using var first = RpcEnvelopeCodec.DecodeResponse(firstFrame);
            using var secondFrame = await client.ReceiveFrameAsync(deadline.Token);
            using var second = RpcEnvelopeCodec.DecodeResponse(secondFrame);
            Assert.Equal(1u, first.RequestId);
            Assert.Equal(deny ? RpcStatus.BadRequest : RpcStatus.NotFound, first.Status);
            Assert.Equal(2u, second.RequestId);
            Assert.Equal(RpcStatus.Ok, second.Status);
        }
        finally
        {
            blocked.ReleaseSend();
            stopping.Cancel();
            await client.DisposeAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class FirstRequestGate(bool deny) : IRpcSessionRequestGate
    {
        internal List<int> Methods { get; } = [];
        public ValueTask<RpcSessionRequestGateResult> EvaluateAsync(
            RpcSessionRequestGateContext context, CancellationToken cancellationToken = default)
        {
            Methods.Add(context.MethodId);
            return new(deny && context.MethodId == 1
                ? RpcSessionRequestGateResult.Deny("first") : RpcSessionRequestGateResult.Allow);
        }
    }

    [Fact]
    public async Task RunAsync_WhenOverloadResponseIsBlocked_StopsReadingRequestsUntilSendCompletes()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var blockingServerTransport = new BlockingSendTransport(serverTransport);
        var firstRequestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRequest = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(blockingServerTransport, "overload-client"))
            .UseLimits(limits =>
            {
                limits.MaxConcurrentRequestsPerSession = 1;
                limits.MaxQueuedRequestsPerSession = 0;
            })
            .ConfigureServices(registry => registry.RegisterRaw(
                1,
                1,
                async (_, _, _, cancellationToken) =>
                {
                    firstRequestStarted.TrySetResult();
                    await releaseFirstRequest.Task.WaitAsync(cancellationToken);
                    return RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty);
                }))
            .Build();

        await clientTransport.ConnectAsync();
        await blockingServerTransport.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();

        try
        {
            await SendRequestAsync(clientTransport, 1);
            await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await SendRequestAsync(clientTransport, 2);
            await blockingServerTransport.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await SendRequestAsync(clientTransport, 3);

            await Assert.ThrowsAsync<TimeoutException>(() =>
                blockingServerTransport.ThirdReceiveStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(500)));

            blockingServerTransport.ReleaseSend();
            await blockingServerTransport.ThirdReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            blockingServerTransport.ReleaseSend();
            releaseFirstRequest.TrySetResult();
            cts.Cancel();
            await clientTransport.DisposeAsync();
            await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task RunAsync_WhenHandlerIgnoresCancellation_AbortsAtShutdownDeadline()
    {
        var shutdownTimeout = TimeSpan.FromMilliseconds(500);
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var trackingServerTransport = new DelayedDisposalTransport(serverTransport);
        var serializer = new JsonRpcSerializer();
        var service = new ShutdownBlockingService();
        var observer = new RecordingSessionLifecycleObserver();
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(serializer)
            .UseAcceptor(new QueueConnectionAcceptor(trackingServerTransport, "stuck-handler"))
            .UseShutdownTimeout(shutdownTimeout)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(registry => registry
                .RegisterPerConnection(1, (_, _) => service)
                .Register<int>(1, static (current, _, _) => current.HandleAsync()))
            .Build();

        await clientTransport.ConnectAsync();
        await trackingServerTransport.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();

        try
        {
            await SendRequestAsync(clientTransport, serializer, 1, 0);
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cts.Cancel();

            await trackingServerTransport.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(100);
            Assert.False(runTask.IsCompleted);
            trackingServerTransport.ReleaseDispose();

            var exception = await Assert.ThrowsAsync<RpcServerShutdownTimeoutException>(() =>
                runTask.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal(shutdownTimeout, exception.ShutdownTimeout);
            Assert.Equal(1, exception.ActiveSessionCount);
            Assert.True(trackingServerTransport.Disposed.Task.IsCompleted);
            Assert.False(service.Disposed.Task.IsCompleted);
        }
        finally
        {
            service.Release();
            await service.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(service.DisposedWhileRunning);
            await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await clientTransport.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunAsync_WhenHandlerObservesCancellation_CompletesGracefullyBeforeDeadline()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var trackingServerTransport = new DisposalTrackingTransport(serverTransport);
        var handlerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(new QueueConnectionAcceptor(trackingServerTransport, "cooperative-handler"))
            .UseShutdownTimeout(TimeSpan.FromSeconds(2))
            .ConfigureServices(registry => registry.RegisterRaw(
                1,
                1,
                async (_, _, _, cancellationToken) =>
                {
                    handlerStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty);
                }))
            .Build();

        await clientTransport.ConnectAsync();
        await trackingServerTransport.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();

        await SendRequestAsync(clientTransport, 1);
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();

        var exception = await Record.ExceptionAsync(() => runTask.WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Null(exception);
        await trackingServerTransport.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_WhenForcedTransportAbortStalls_StillReturnsWithinABoundedWindow()
    {
        var shutdownTimeout = TimeSpan.FromMilliseconds(100);
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var delayedServerTransport = new DelayedDisposalTransport(serverTransport);
        var serializer = new JsonRpcSerializer();
        var service = new ShutdownBlockingService();
        var observer = new RecordingSessionLifecycleObserver();
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(serializer)
            .UseAcceptor(new QueueConnectionAcceptor(delayedServerTransport, "stalled-abort"))
            .UseShutdownTimeout(shutdownTimeout)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(registry => registry
                .RegisterPerConnection(1, (_, _) => service)
                .Register<int>(1, static (current, _, _) => current.HandleAsync()))
            .Build();

        await clientTransport.ConnectAsync();
        await delayedServerTransport.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();

        try
        {
            await SendRequestAsync(clientTransport, serializer, 1, 0);
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            cts.Cancel();

            var exception = await Assert.ThrowsAsync<RpcServerShutdownTimeoutException>(() =>
                runTask.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal(shutdownTimeout, exception.ShutdownTimeout);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
                $"The bounded shutdown phases took {stopwatch.Elapsed}.");
            Assert.False(delayedServerTransport.Disposed.Task.IsCompleted);
        }
        finally
        {
            delayedServerTransport.ReleaseDispose();
            service.Release();
            await delayedServerTransport.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await service.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await clientTransport.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunAsync_ShutdownDeadlineIsSharedAcrossActiveSessions()
    {
        var shutdownTimeout = TimeSpan.FromMilliseconds(500);
        LoopbackTransport.CreatePair(out var firstClient, out var firstServer);
        LoopbackTransport.CreatePair(out var secondClient, out var secondServer);
        var firstTrackingServer = new DisposalTrackingTransport(firstServer);
        var secondTrackingServer = new DisposalTrackingTransport(secondServer);
        var acceptor = new ChannelConnectionAcceptor();
        var handlersStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandlers = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var observer = new TwoConnectionLifecycleObserver();
        var startedCount = 0;
        using var cts = new CancellationTokenSource();
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(acceptor)
            .UseShutdownTimeout(shutdownTimeout)
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(registry => registry.RegisterRaw(
                1,
                1,
                async (_, _, _, _) =>
                {
                    if (Interlocked.Increment(ref startedCount) == 2)
                        handlersStarted.TrySetResult();
                    await releaseHandlers.Task;
                    return RpcRawResult.Ok(ReadOnlyMemory<byte>.Empty);
                }))
            .Build();

        await firstClient.ConnectAsync();
        await secondClient.ConnectAsync();
        await firstTrackingServer.ConnectAsync();
        await secondTrackingServer.ConnectAsync();
        var runTask = host.RunAsync(cts.Token).AsTask();
        acceptor.Enqueue(new RpcAcceptedConnection(firstTrackingServer, "first-stuck-handler"));
        acceptor.Enqueue(new RpcAcceptedConnection(secondTrackingServer, "second-stuck-handler"));

        try
        {
            await SendRequestAsync(firstClient, 1);
            await SendRequestAsync(secondClient, 2);
            await handlersStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            cts.Cancel();
            var exception = await Assert.ThrowsAsync<RpcServerShutdownTimeoutException>(() =>
                runTask.WaitAsync(TimeSpan.FromSeconds(2)));

            Assert.Equal(2, exception.ActiveSessionCount);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromMilliseconds(800),
                $"The shared shutdown deadline took {stopwatch.Elapsed}.");
            await firstTrackingServer.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await secondTrackingServer.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseHandlers.TrySetResult();
            await observer.AllDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await firstClient.DisposeAsync();
            await secondClient.DisposeAsync();
        }
    }

    [Fact]
    public async Task RunAsync_GeneratesUniqueConnectionIdsForMatchingDisplayNames()
    {
        var observer = new TwoConnectionLifecycleObserver();
        var acceptor = new QueueConnectionAcceptor(
            new RpcAcceptedConnection(new EmptyFrameTransport(), "shared-display-name"),
            new RpcAcceptedConnection(new EmptyFrameTransport(), "shared-display-name"));
        using var cts = new CancellationTokenSource();

        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(_ => new ValueTask<IRpcConnectionAcceptor>(acceptor))
            .UseSessionLifecycleObserver(observer)
            .ConfigureServices(_ => { })
            .Build();

        var runTask = host.RunAsync(cts.Token).AsTask();

        await observer.AllDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));

        var started = observer.StartedContexts.ToArray();
        Assert.Equal(2, started.Length);
        Assert.All(started, context => Assert.Equal("shared-display-name", context.DisplayName));
        Assert.Equal(2, started.Select(context => context.ConnectionId).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(started, context => context.ConnectionId == context.DisplayName);
    }

    [Fact]
    public void BindFromAssembly_UsesAssemblyLevelGeneratedBinderAttribute()
    {
        var registry = new RpcServiceRegistry();

        RpcGeneratedServiceBinder.BindFromAssembly(typeof(TestGeneratedBinder).Assembly, registry);

        Assert.False(registry.IsEmpty);
        Assert.True(registry.TryGetHandler(7, 9, out _));
    }

    private sealed class NoopConnectionAcceptor : IRpcConnectionAcceptor
    {
        public string ListenAddress => "test://noop";

        public ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            return ValueTask.FromException<RpcAcceptedConnection>(new NotSupportedException());
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingNeverAcceptAcceptor : IRpcConnectionAcceptor
    {
        private readonly Action _onDispose;

        public TrackingNeverAcceptAcceptor(Action onDispose) => _onDispose = onDispose;

        public string ListenAddress => "test://tracking";

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return default!;
        }

        public ValueTask DisposeAsync()
        {
            _onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSessionLifecycleObserver : IRpcSessionLifecycleObserver
    {
        private readonly Func<RpcSessionLifecycleContext, Exception?, ValueTask>? _onDisconnected;

        public RecordingSessionLifecycleObserver(
            Func<RpcSessionLifecycleContext, Exception?, ValueTask>? onDisconnected = null)
        {
            _onDisconnected = onDisconnected;
        }

        public List<RpcSessionLifecycleContext> StartedContexts { get; } = [];

        public List<(RpcSessionLifecycleContext Context, Exception? Error)> DisconnectedContexts { get; } = [];

        public TaskCompletionSource Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSessionStartedAsync(
            RpcSessionLifecycleContext context,
            CancellationToken cancellationToken = default)
        {
            StartedContexts.Add(context);
            return default;
        }

        public ValueTask OnSessionDisconnectedAsync(
            RpcSessionLifecycleContext context,
            Exception? error,
            CancellationToken cancellationToken = default)
        {
            DisconnectedContexts.Add((context, error));
            Disconnected.TrySetResult();
            return _onDisconnected is null
                ? default
                : _onDisconnected(context, error);
        }
    }

    private sealed class QueueConnectionAcceptor(params RpcAcceptedConnection[] connections) : IRpcConnectionAcceptor
    {
        private readonly Queue<RpcAcceptedConnection> _connections = new(connections);

        public QueueConnectionAcceptor(ITransport transport, string displayName)
            : this(new RpcAcceptedConnection(transport, displayName)) { }

        public string ListenAddress => "test://queue";

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (_connections.TryDequeue(out var next))
                return next;

            // No more fixture connections means idle, not an independent listener failure.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }

        public ValueTask DisposeAsync() => default;
    }

    private sealed class ChannelConnectionAcceptor : IRpcConnectionAcceptor
    {
        private readonly System.Threading.Channels.Channel<RpcAcceptedConnection> _connections =
            System.Threading.Channels.Channel.CreateUnbounded<RpcAcceptedConnection>();

        public string ListenAddress => "test://channel";

        public void Enqueue(RpcAcceptedConnection connection)
        {
            Assert.True(_connections.Writer.TryWrite(connection));
        }

        public ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            return _connections.Reader.ReadAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            _connections.Writer.TryComplete();
            return default;
        }
    }

    private sealed class TwoConnectionLifecycleObserver : IRpcSessionLifecycleObserver
    {
        private int _disconnected;

        public System.Collections.Concurrent.ConcurrentQueue<RpcSessionLifecycleContext> StartedContexts { get; } = new();

        public TaskCompletionSource AllDisconnected { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSessionStartedAsync(
            RpcSessionLifecycleContext context,
            CancellationToken cancellationToken = default)
        {
            StartedContexts.Enqueue(context);
            return default;
        }

        public ValueTask OnSessionDisconnectedAsync(
            RpcSessionLifecycleContext context,
            Exception? error,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _disconnected) == 2)
                AllDisconnected.TrySetResult();

            return default;
        }
    }

    private sealed class EmptyFrameTransport : ITransport
    {
        public bool IsConnected { get; private set; } = true;

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return default;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return default;
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            return ValueTask.FromResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return default;
        }
    }

    private sealed class BlockingFaultingKeepAliveTransport : ITransport
    {
        private readonly TaskCompletionSource _disconnect =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSend =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sending;

        public TaskCompletionSource SendStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DisposedWhileSending { get; private set; }

        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return default;
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            Interlocked.Exchange(ref _sending, 1);
            SendStarted.TrySetResult();
            try
            {
                await _releaseSend.Task;
                throw new IOException("keepalive send failed");
            }
            finally
            {
                Interlocked.Exchange(ref _sending, 0);
            }
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            await _disconnect.Task.WaitAsync(ct);
            IsConnected = false;
            return TransportFrame.Empty;
        }

        public ValueTask DisposeAsync()
        {
            DisposedWhileSending = Volatile.Read(ref _sending) != 0;
            IsConnected = false;
            Disposed.TrySetResult();
            return default;
        }

        public void DisconnectNaturally()
        {
            _disconnect.TrySetResult();
        }

        public void ReleaseSend()
        {
            _releaseSend.TrySetResult();
        }
    }

    private sealed class BlockingTransport(bool ignoreReceiveCancellation = false) : ITransport
    {
        public int DisposeCount { get; private set; }
        private readonly TaskCompletionSource<TransportFrame> _receiveCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConnected { get; private set; } = true;

        public TaskCompletionSource ReceiveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return default;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return default;
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            ReceiveStarted.TrySetResult();
            return await _receiveCompletion.Task.WaitAsync(ignoreReceiveCancellation ? CancellationToken.None : ct);
        }

        public void CompleteReceive()
        {
            _receiveCompletion.TrySetResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            IsConnected = false;
            if (ignoreReceiveCancellation)
                CompleteReceive();
            Disposed.TrySetResult();
            return default;
        }
    }

    private sealed class BlockingSendTransport(ITransport inner) : ITransport
    {
        private readonly TaskCompletionSource _releaseSend =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _receiveCount;

        public bool IsConnected => inner.IsConnected;

        public TaskCompletionSource SendStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ThirdReceiveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            return inner.ConnectAsync(ct);
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            SendStarted.TrySetResult();
            await _releaseSend.Task.WaitAsync(ct);
            await inner.SendFrameAsync(frame, ct);
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _receiveCount) == 3)
                ThirdReceiveStarted.TrySetResult();

            return inner.ReceiveFrameAsync(ct);
        }

        public void ReleaseSend()
        {
            _releaseSend.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }

    private sealed class DisposalTrackingTransport(ITransport inner) : ITransport
    {
        public bool IsConnected => inner.IsConnected;

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            return inner.ConnectAsync(ct);
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return inner.SendFrameAsync(frame, ct);
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return inner.ReceiveFrameAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await inner.DisposeAsync();
            }
            finally
            {
                Disposed.TrySetResult();
            }
        }
    }

    private sealed class DelayedDisposalTransport(ITransport inner) : ITransport
    {
        private readonly TaskCompletionSource _releaseDispose = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConnected => inner.IsConnected;

        public TaskCompletionSource DisposeStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) =>
            inner.SendFrameAsync(frame, ct);

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default) =>
            inner.ReceiveFrameAsync(ct);

        public void ReleaseDispose() => _releaseDispose.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            DisposeStarted.TrySetResult();
            await _releaseDispose.Task;
            try
            {
                await inner.DisposeAsync();
            }
            finally
            {
                Disposed.TrySetResult();
            }
        }
    }

    private sealed class ShutdownBlockingService : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _running;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DisposedWhileRunning { get; private set; }

        public async ValueTask HandleAsync()
        {
            Interlocked.Exchange(ref _running, 1);
            Started.TrySetResult();
            await _release.Task;
            Interlocked.Exchange(ref _running, 0);
        }

        public void Release()
        {
            _release.TrySetResult();
        }

        public ValueTask DisposeAsync()
        {
            DisposedWhileRunning = Volatile.Read(ref _running) != 0;
            Disposed.TrySetResult();
            return default;
        }
    }

    private sealed class ThrowOnceRequestGate : IRpcSessionRequestGate
    {
        private int _calls;

        public ValueTask<RpcSessionRequestGateResult> EvaluateAsync(
            RpcSessionRequestGateContext context,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new InvalidOperationException("request gate exploded");

            return new ValueTask<RpcSessionRequestGateResult>(RpcSessionRequestGateResult.Allow);
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly System.Threading.Channels.Channel<LogEntry> _entries =
            System.Threading.Channels.Channel.CreateUnbounded<LogEntry>();

        public ILogger CreateLogger(string categoryName)
        {
            return new RecordingLogger(categoryName, _entries.Writer);
        }

        public async Task<LogEntry> WaitForEntryAsync(
            Func<LogEntry, bool> predicate,
            CancellationToken cancellationToken)
        {
            while (await _entries.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_entries.Reader.TryRead(out var entry))
                {
                    if (predicate(entry))
                        return entry;
                }
            }

            throw new InvalidOperationException("The logger provider completed before a matching entry was written.");
        }

        public void Dispose()
        {
            _entries.Writer.TryComplete();
        }

        public sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

        private sealed class RecordingLogger(
            string category,
            System.Threading.Channels.ChannelWriter<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.TryWrite(new LogEntry(category, logLevel, formatter(state, exception), exception));
            }
        }
    }

    private static async ValueTask SendRequestAsync(ITransport transport, uint requestId, int methodId = 1)
    {
        using var frame = RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = requestId,
            ServiceId = 1,
            MethodId = methodId,
            Payload = ReadOnlyMemory<byte>.Empty
        });
        await transport.SendFrameAsync(frame.Memory);
    }

    private static async ValueTask SendRequestAsync<TRequest>(
        ITransport transport,
        IRpcSerializer serializer,
        uint requestId,
        TRequest request)
    {
        using var payload = serializer.SerializeFrame(request);
        using var frame = RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = requestId,
            ServiceId = 1,
            MethodId = 1,
            Payload = payload.ToArray()
        });
        await transport.SendFrameAsync(frame.Memory);
    }
}

public static class TestGeneratedBinder
{
    public static void BindAll(RpcServiceRegistry registry)
    {
        registry.Register(7, 9, static (session, request, ct) => ValueTask.FromResult(
            RpcServerResponse.Encode(request.RequestId, RpcStatus.Ok, ReadOnlyMemory<byte>.Empty)));
    }
}
