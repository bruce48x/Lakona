using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Lakona.Rpc.Tests;

public class RpcClientRuntimeTests
{
    private static readonly RpcMethod<string, string> EchoMethod = new(1, 1);
    private static readonly RpcMethod<string, RpcVoid> VoidMethod = new(1, 1);
    private static readonly RpcMethod<int, int> DoubleMethod = new(1, 1);
    private static readonly RpcNotificationMethod<string> NotifyNotificationMethod = new(1, 1);

    private static byte[] SerializeBytes<T>(IRpcSerializer serializer, T value)
    {
        using var frame = serializer.SerializeFrame(value);
        return frame.ToArray();
    }

    [Fact]
    public async Task CallAsync_ReturnsResult()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serverSerializer = new JsonRpcSerializer();
        var clientSerializer = new DestinationTrackingRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serverSerializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
        {
            var arg = serverSerializer.Deserialize<string>(req.Payload.Memory);
            var result = SerializeBytes(serverSerializer, $"Hello {arg}");
            return new ValueTask<RpcServerResponse>(RpcServerResponse.Encode(req.RequestId, RpcStatus.Ok, result));
        });

        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, clientSerializer);
        await client.StartAsync();

        var response = await client.CallAsync(EchoMethod, "World");
        Assert.Equal("Hello World", response);
        Assert.Equal(1, clientSerializer.EnvelopeWriteCount);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task RpcClientOptions_SecurityConfig_WrapsTransportForRuntime()
    {
        LoopbackTransport.CreatePair(out var rawClientTransport, out var rawServerTransport);
        var serializer = new JsonRpcSerializer();
        var security = new TransportSecurityConfig
        {
            EnableCompression = true,
            CompressionThresholdBytes = 0
        };

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(
            new TransformingTransport(rawServerTransport, security),
            serializer,
            ownsTransport: false,
            registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
        {
            var arg = serializer.Deserialize<string>(req.Payload.Memory);
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, SerializeBytes(serializer, arg + "-secured")));
        });

        await server.StartAsync();

        var options = new RpcClientOptions(rawClientTransport, serializer)
            .UseSecurity(clientSecurity =>
            {
                clientSecurity.EnableCompression = true;
                clientSecurity.CompressionThresholdBytes = 0;
            });
        var client = new RpcClientRuntime(options);
        await client.StartAsync();

        var response = await client.CallAsync(EchoMethod, "hello");
        Assert.Equal("hello-secured", response);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task CallAsync_VoidReturn()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
            new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, Array.Empty<byte>())));

        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync();

        var result = await client.CallAsync(VoidMethod, "test");
        Assert.Same(RpcVoid.Instance, result);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task CallAsync_InternalError_ThrowsRpcException()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
            throw new InvalidOperationException("handler exploded"));

        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync();

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            client.CallAsync(EchoMethod, "test").AsTask());
        Assert.Equal(RpcStatus.InternalError, ex.Status);
        Assert.Equal("RPC server failed to process the request.", ex.ErrorMessage);
        Assert.Equal(1, ex.ServiceId);
        Assert.Equal(1, ex.MethodId);
        Assert.Contains("InternalError", ex.Message);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task CallAsync_Cancellation_PropagatedCorrectly()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        // Don't start a server so the call will hang
        var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.CallAsync(EchoMethod, "test", cts.Token).AsTask());

        await client.DisposeAsync();
        await serverTransport.DisposeAsync();
    }

    [Fact]
    public async Task CallAsync_CanceledBeforeLateResponse_ReleasesResponseFramePromptly()
    {
        var transport = new LateResponseClientTransport();
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(transport, serializer);
        await client.StartAsync();

        using var callCts = new CancellationTokenSource();
        var call = client.CallAsync(EchoMethod, "cancel-me", callCts.Token).AsTask();
        var requestId = await transport.RequestSent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callCts.Cancel();
        await Assert.ThrowsAsync<TaskCanceledException>(() => call);

        transport.DeliverResponse(requestId, new byte[1024 * 1024]);
        var returnedPromptly = await transport.ResponseBufferReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await client.DisposeAsync();
        Assert.True(returnedPromptly, "The orphan response retained its pooled buffer after the receive loop continued.");
    }

    [Fact]
    public async Task StartAsync_CalledTwice_Throws()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        await client.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.StartAsync().AsTask());

        await client.DisposeAsync();
        await serverTransport.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_CanBeCalledMultipleTimes()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        await client.StartAsync();

        await client.DisposeAsync();
        await client.DisposeAsync();

        await serverTransport.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_FailsPendingCalls()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        await client.StartAsync();

        await serverTransport.ConnectAsync();
        var callTask = client.CallAsync(EchoMethod, "pending").AsTask();
        using (var requestFrame = await serverTransport.ReceiveFrameAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        using (var request = RpcEnvelopeCodec.DecodeRequest(requestFrame))
            Assert.Equal("pending", serializer.Deserialize<string>(request.Payload.Memory));
        Assert.False(callTask.IsCompleted);
        await client.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => callTask);
        await serverTransport.DisposeAsync();
    }

    [Fact]
    public async Task DisposeAsync_DuringPendingReceive_Completes()
    {
        var transport = new IdleClientTransport();
        var client = new RpcClientRuntime(transport, new JsonRpcSerializer());

        await client.StartAsync();

        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CallAsync_WhenSendFails_RemovesPendingRequest()
    {
        var transport = new ThrowingSendClientTransport();
        var client = new RpcClientRuntime(transport, new JsonRpcSerializer());

        await client.StartAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallAsync(EchoMethod, "send-fail").AsTask());

        Assert.Equal("send failed", ex.Message);
        Assert.Equal(0, GetPendingRequestCount(client));
        Assert.Equal(RpcClientConnectionState.Connected, client.ConnectionState);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.CallAsync(EchoMethod, "next").AsTask());
        Assert.Equal(2, transport.SendCount);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task Disconnected_EventFired_OnTransportClose()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        var disconnectedTcs = new TaskCompletionSource<Exception?>();
        client.Disconnected += ex => disconnectedTcs.TrySetResult(ex);

        await client.StartAsync();

        await serverTransport.DisposeAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        cts.Token.Register(() => disconnectedTcs.TrySetCanceled());

        var disconnectError = await disconnectedTcs.Task;
        // Event was fired (could be null for graceful or non-null for error)

        await client.DisposeAsync();
    }

    [Fact]
    public async Task NotificationHandler_ReceivesNotificationFromServer()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);

        string? receivedMessage = null;
        var pushReceived = new TaskCompletionSource<bool>();
        client.RegisterNotificationHandler(NotifyNotificationMethod, (payload) =>
        {
            receivedMessage = payload;
            pushReceived.TrySetResult(true);
        });

        await client.StartAsync();

        await server.SendNotificationAsync(1, 1, "hello from server");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        cts.Token.Register(() => pushReceived.TrySetCanceled());
        await pushReceived.Task;

        Assert.Equal("hello from server", receivedMessage);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task NotificationHandler_Exception_DoesNotDisconnectClient()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
        {
            var arg = serializer.Deserialize<string>(req.Payload.Memory);
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, SerializeBytes(serializer, arg.ToUpperInvariant())));
        });

        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        var observed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationHandlerException += context => observed.TrySetResult(context.Exception);
        var failure = new InvalidOperationException("notification exploded");
        client.RegisterNotificationHandler(NotifyNotificationMethod, _ => throw failure);

        await client.StartAsync();
        await server.SendNotificationAsync(1, 1, "boom");
        Assert.Same(failure, await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var response = await client.CallAsync(EchoMethod, "still-alive");
        Assert.Equal("STILL-ALIVE", response);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task NotificationHandler_Exception_RaisesObservableEvent()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        var observed = new TaskCompletionSource<RpcNotificationHandlerExceptionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotificationHandlerException += context => observed.TrySetResult(context);
        client.RegisterNotificationHandler(NotifyNotificationMethod, _ => throw new InvalidOperationException("notification exploded"));

        await client.StartAsync();
        await server.SendNotificationAsync(1, 1, "boom");

        var context = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, context.ServiceId);
        Assert.Equal(1, context.MethodId);
        Assert.Equal(typeof(string), context.PayloadType);
        Assert.Equal("notification exploded", context.Exception.Message);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task NotificationHandlerExceptionSubscriber_Exception_DoesNotStopNotificationDispatch()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(loggerProvider));

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var diagnosticObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RpcClientRuntime(clientTransport, serializer, loggerFactory: loggerFactory);
        client.NotificationHandlerException += _ => throw new InvalidOperationException("diagnostic subscriber exploded");
        client.NotificationHandlerException += _ => diagnosticObserved.TrySetResult();
        client.RegisterNotificationHandler<string>(NotifyNotificationMethod, payload =>
        {
            if (payload == "first")
                throw new InvalidOperationException("notification exploded");

            secondHandled.TrySetResult();
        });

        await client.StartAsync();
        await server.SendNotificationAsync(1, 1, "first");
        await server.SendNotificationAsync(1, 1, "second");

        await diagnosticObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await secondHandled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains(
            loggerProvider.Entries,
            entry => entry.Level == LogLevel.Error
                     && entry.Exception?.Message == "diagnostic subscriber exploded");

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task UnhandledNotification_RaisesObservableEvent()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        var observed = new TaskCompletionSource<RpcUnhandledNotificationContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.UnhandledNotificationReceived += context => observed.TrySetResult(context);

        await client.StartAsync();
        await server.SendNotificationAsync(1, 1, "unhandled");

        var context = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, context.ServiceId);
        Assert.Equal(1, context.MethodId);
        Assert.True(context.PayloadLength > 0);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task UnhandledNotificationSubscriber_Exception_DoesNotStopNotificationDispatch()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var loggerProvider = new RecordingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(loggerProvider));

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var observedCount = 0;
        var bothObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RpcClientRuntime(clientTransport, serializer, loggerFactory: loggerFactory);
        client.UnhandledNotificationReceived += _ => throw new InvalidOperationException("diagnostic subscriber exploded");
        client.UnhandledNotificationReceived += _ =>
        {
            if (Interlocked.Increment(ref observedCount) == 2)
                bothObserved.TrySetResult();
        };

        await client.StartAsync();
        await server.SendNotificationAsync(1, 1, "first");
        await server.SendNotificationAsync(1, 1, "second");

        await bothObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains(
            loggerProvider.Entries,
            entry => entry.Level == LogLevel.Error
                     && entry.Exception?.Message == "diagnostic subscriber exploded");

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public void RegisterNotificationHandler_DuplicateHandler_Throws()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out _);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        client.RegisterNotificationHandler(NotifyNotificationMethod, _ => { });

        Assert.Throws<InvalidOperationException>(() =>
            client.RegisterNotificationHandler(NotifyNotificationMethod, _ => { }));
    }

    [Fact]
    public async Task AsyncNotificationHandler_YieldsToNextNotification()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var handled = new ConcurrentQueue<string>();
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RpcClientRuntime(clientTransport, serializer);
        client.RegisterNotificationHandler<string>(NotifyNotificationMethod, async payload =>
        {
            if (payload == "first")
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task;
            }

            handled.Enqueue(payload);
            if (payload == "first") firstFinished.TrySetResult();
            if (payload == "second")
                secondHandled.TrySetResult();
        });

        await client.StartAsync();

        await server.SendNotificationAsync(1, 1, "first");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await server.SendNotificationAsync(1, 1, "second");
        await secondHandled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { "second" }, handled.ToArray());

        releaseFirst.SetResult();
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await client.DisposeAsync();
        Assert.Equal(new[] { "second", "first" }, handled.ToArray());
        await server.StopAsync();
    }

    [Fact]
    public async Task AwaitingNotificationHandler_DoesNotBlockResponses()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, (_, req, ct) =>
        {
            var arg = serializer.Deserialize<string>(req.Payload.Memory);
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, SerializeBytes(serializer, arg + "-reply")));
        });

        await server.StartAsync();

        var pushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNotificationHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RpcClientRuntime(clientTransport, serializer);
        client.RegisterNotificationHandler(NotifyNotificationMethod, async _ =>
        {
            pushStarted.TrySetResult();
            await releaseNotificationHandler.Task;
        });

        await client.StartAsync();

        await server.SendNotificationAsync(1, 1, "block");
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var response = await client.CallAsync(EchoMethod, "fast");
        Assert.Equal("fast-reply", response);

        releaseNotificationHandler.TrySetResult();

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public void RegisterNotificationHandler_NullHandler_Throws()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out _);
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(clientTransport, serializer);

        Assert.Throws<ArgumentNullException>(() =>
            client.RegisterNotificationHandler(NotifyNotificationMethod, null!));
    }

    [Fact]
    public void Constructor_NullTransport_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new RpcClientRuntime(null!, new JsonRpcSerializer()));
    }

    [Fact]
    public void Constructor_NullSerializer_Throws()
    {
        LoopbackTransport.CreatePair(out var client, out var server);
        Assert.Throws<ArgumentNullException>(() => new RpcClientRuntime(client, null!));
    }

    [Fact]
    public async Task MultipleConcurrentCalls_AllResolveCorrectly()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);
        registry.Register(1, 1, async (_, req, ct) =>
        {
            var arg = serializer.Deserialize<int>(req.Payload.Memory);
            await Task.Delay(10, ct);
            return RpcServerResponse.Encode(req.RequestId, RpcStatus.Ok, SerializeBytes(serializer, arg * 2));
        });

        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer);
        await client.StartAsync();

        var tasks = Enumerable.Range(1, 20)
            .Select(i => client.CallAsync(DoubleMethod, i).AsTask())
            .ToArray();

        var results = await Task.WhenAll(tasks);

        for (int i = 0; i < 20; i++)
            Assert.Equal((i + 1) * 2, results[i]);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task CallAsync_RequestIdCollision_ReusesNextAvailableId()
    {
        var serializer = new JsonRpcSerializer();
        var transport = new ControlledClientTransport();
        var client = new RpcClientRuntime(transport, serializer);
        await client.StartAsync();

        SetNextRequestId(client, 0);
        var firstCall = client.CallAsync(EchoMethod, "first").AsTask();
        await transport.WaitForSentRequestCountAsync(1);

        SetNextRequestId(client, 0);
        var secondCall = client.CallAsync(EchoMethod, "second").AsTask();
        await transport.WaitForSentRequestCountAsync(2);

        Assert.Equal(new uint[] { 1, 2 }, transport.SentRequestIds.ToArray());

        transport.Complete(1, SerializeBytes(serializer, "ok-1"));
        transport.Complete(2, SerializeBytes(serializer, "ok-2"));

        Assert.Equal("ok-1", await firstCall);
        Assert.Equal("ok-2", await secondCall);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task CallAsync_RequestIdWraparound_SkipsZeroAndCollisions()
    {
        var serializer = new JsonRpcSerializer();
        var transport = new ControlledClientTransport();
        var client = new RpcClientRuntime(transport, serializer);
        await client.StartAsync();

        SetNextRequestId(client, -2);
        var firstCall = client.CallAsync(EchoMethod, "first").AsTask();
        await transport.WaitForSentRequestCountAsync(1);

        SetNextRequestId(client, -2);
        var secondCall = client.CallAsync(EchoMethod, "second").AsTask();
        await transport.WaitForSentRequestCountAsync(2);

        Assert.Equal(new uint[] { uint.MaxValue, 1 }, transport.SentRequestIds.ToArray());

        transport.Complete(uint.MaxValue, SerializeBytes(serializer, "wrapped-max"));
        transport.Complete(1, SerializeBytes(serializer, "wrapped-one"));

        Assert.Equal("wrapped-max", await firstCall);
        Assert.Equal("wrapped-one", await secondCall);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task KeepAlive_WithServerPong_UpdatesLastRtt()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();

        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);
        await server.StartAsync();

        var client = new RpcClientRuntime(clientTransport, serializer, new RpcKeepAliveOptions
        {
            Enabled = true,
            Interval = TimeSpan.FromMilliseconds(50),
            Timeout = TimeSpan.FromMilliseconds(250),
            MeasureRtt = true
        });

        await client.StartAsync();

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (client.LastRtt is null && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.NotNull(client.LastRtt);
        Assert.False(client.TimedOutByKeepAlive);

        await client.DisposeAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task KeepAlive_TimeoutDisconnectsClient()
    {
        var transport = new IdleClientTransport();
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(transport, serializer, new RpcKeepAliveOptions
        {
            Enabled = true,
            Interval = TimeSpan.FromMilliseconds(40),
            Timeout = TimeSpan.FromMilliseconds(120),
            MeasureRtt = true
        });

        var disconnectedTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += ex => disconnectedTcs.TrySetResult(ex);

        await client.StartAsync();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var registration = timeoutCts.Token.Register(() => disconnectedTcs.TrySetCanceled());
        var error = await disconnectedTcs.Task;

        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("keepalive", timeout.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(client.TimedOutByKeepAlive);

        await client.DisposeAsync();
    }

    [Fact]
    public async Task KeepAlive_OutgoingTrafficDoesNotSuppressTimeout()
    {
        var transport = new IdleClientTransport();
        var serializer = new JsonRpcSerializer();
        var client = new RpcClientRuntime(transport, serializer, new RpcKeepAliveOptions
        {
            Enabled = true,
            Interval = TimeSpan.FromMilliseconds(40),
            Timeout = TimeSpan.FromMilliseconds(120),
            MeasureRtt = true
        });

        var disconnectedTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += ex => disconnectedTcs.TrySetResult(ex);

        await client.StartAsync();

        using var spamCts = new CancellationTokenSource();
        var spamTask = Task.Run(async () =>
        {
            while (!spamCts.Token.IsCancellationRequested)
            {
                using var callCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5));
                try
                {
                    await client.CallAsync(EchoMethod, "spam", callCts.Token);
                }
                catch
                {
                }

                try
                {
                    await Task.Delay(20, spamCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var registration = timeoutCts.Token.Register(() => disconnectedTcs.TrySetCanceled());
        var error = await disconnectedTcs.Task;

        spamCts.Cancel();
        await spamTask;

        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("keepalive", timeout.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(client.TimedOutByKeepAlive);

        await client.DisposeAsync();
    }

    private sealed class IdleClientTransport : ITransport
    {
        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return ValueTask.CompletedTask;
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return TransportFrame.Empty;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControlledClientTransport : ITransport
    {
        private readonly Channel<TransportFrame> _responses = Channel.CreateUnbounded<TransportFrame>();
        private readonly ConcurrentQueue<uint> _sentRequestIds = new();

        public IReadOnlyCollection<uint> SentRequestIds => _sentRequestIds;

        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            using var ownedFrame = TransportFrame.CopyOf(frame.Span);
            using var request = RpcEnvelopeCodec.DecodeRequest(ownedFrame);
            _sentRequestIds.Enqueue(request.RequestId);
            return ValueTask.CompletedTask;
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return await _responses.Reader.ReadAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _responses.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }

        public void Complete(uint requestId, byte[] payload)
        {
            _responses.Writer.TryWrite(RpcEnvelopeCodec.EncodeResponse(new RpcResponseEnvelope
            {
                RequestId = requestId,
                Status = RpcStatus.Ok,
                Payload = payload
            }));
        }

        public async Task WaitForSentRequestCountAsync(int count)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (_sentRequestIds.Count < count)
                await Task.Delay(10, cts.Token);
        }
    }

    private sealed class LateResponseClientTransport : ITransport
    {
        private readonly Channel<TransportFrame> _responses = Channel.CreateUnbounded<TransportFrame>();
        private byte[]? _responseBuffer;
        private int _receiveCount;

        public TaskCompletionSource<uint> RequestSent { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> ResponseBufferReturned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return default;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            using var ownedFrame = TransportFrame.CopyOf(frame.Span);
            using var request = RpcEnvelopeCodec.DecodeRequest(ownedFrame);
            RequestSent.TrySetResult(request.RequestId);
            return default;
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _receiveCount) == 1)
                return await _responses.Reader.ReadAsync(ct);

            var responseBuffer = _responseBuffer
                ?? throw new InvalidOperationException("Response buffer was not captured.");
            var rented = ArrayPool<byte>.Shared.Rent(responseBuffer.Length);
            ResponseBufferReturned.TrySetResult(ReferenceEquals(responseBuffer, rented));
            ArrayPool<byte>.Shared.Return(rented);

            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return TransportFrame.Empty;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _responses.Writer.TryComplete();
            return default;
        }

        public void DeliverResponse(uint requestId, byte[] payload)
        {
            var response = RpcEnvelopeCodec.EncodeResponse(new RpcResponseEnvelope
            {
                RequestId = requestId,
                Status = RpcStatus.Ok,
                Payload = payload
            });
            if (!MemoryMarshal.TryGetArray(response.Memory, out var segment) || segment.Array is null)
            {
                response.Dispose();
                throw new InvalidOperationException("Response frame is not backed by an array.");
            }

            _responseBuffer = segment.Array;
            if (!_responses.Writer.TryWrite(response))
                response.Dispose();
        }
    }

    private sealed class ThrowingSendClientTransport : ITransport
    {
        public bool IsConnected { get; private set; }
        public int SendCount { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            SendCount++;
            throw new InvalidOperationException("send failed");
        }

        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return TransportFrame.Empty;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return new RecordingLogger(Entries);
        }

        public void Dispose()
        {
        }

        public sealed record LogEntry(LogLevel Level, Exception? Exception);

        private sealed class RecordingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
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
                entries.Enqueue(new LogEntry(logLevel, exception));
            }
        }
    }

    private static int GetPendingRequestCount(RpcClientRuntime client)
    {
        var pendingCollection = typeof(RpcClientRuntime)
            .GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(client)!;
        var pending = pendingCollection.GetType()
            .GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(pendingCollection)!;
        return (int)pending.GetType().GetProperty("Count")!.GetValue(pending)!;
    }

    private static void SetNextRequestId(RpcClientRuntime client, int value)
    {
        typeof(RpcClientRuntime)
            .GetField("_nextId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(client, value);
    }
}
