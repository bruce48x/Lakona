using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Lakona.Rpc.Server;
using Lakona.Rpc.Server.Observability;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Transport.Loopback;

namespace Lakona.Rpc.Tests;

public class RpcSessionTests
{
    private static byte[] SerializeBytes<T>(IRpcSerializer serializer, T value)
    {
        using var frame = serializer.SerializeFrame(value);
        return frame.ToArray();
    }

    [Fact]
    public async Task Register_HandlerReceivesRequest()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);

        uint? receivedRequestId = null;
        registry.Register(1, 1, (_, req, ct) =>
        {
            receivedRequestId = req.RequestId;
            return new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, Array.Empty<byte>()));
        });

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var reqEnv = new RpcRequestEnvelope
        {
            RequestId = 42,
            ServiceId = 1,
            MethodId = 1,
            Payload = SerializeBytes(serializer, "hello")
        };
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(reqEnv));

        using var resp = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.Ok, resp.Status);
        Assert.Equal(42u, receivedRequestId);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task UnregisteredHandler_ReturnsNotFound()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var reqEnv = new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = 999,
            MethodId = 999,
            Payload = Array.Empty<byte>()
        };
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(reqEnv));

        using var resp = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.NotFound, resp.Status);
        Assert.Contains("No handler", resp.ErrorMessage);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task HandlerThrows_ReturnsInternalError()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var logger = new TestLogger();
        var registry = new RpcServiceRegistry();
        var server = new RpcSession(
            serverTransport,
            serializer,
            registry: registry,
            connectionId: Guid.NewGuid().ToString("N"),
            ownsTransport: false,
            keepAlive: null,
            logger: logger);

        registry.Register(1, 1, (_, req, ct) => throw new InvalidOperationException("test error"));

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var reqEnv = new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = 1,
            MethodId = 1,
            Payload = Array.Empty<byte>()
        };
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(reqEnv));

        using var resp = await ReceiveResponseAsync(clientTransport);

        // The response can reach the client before the server logs completion.
        await server.StopAsync();
        await clientTransport.DisposeAsync();

        Assert.Equal(RpcStatus.InternalError, resp.Status);
        Assert.Equal("RPC server failed to process the request.", resp.ErrorMessage);
        Assert.DoesNotContain("test error", resp.ErrorMessage);
        Assert.DoesNotContain(nameof(InvalidOperationException), resp.ErrorMessage);
        Assert.Contains(logger.Entries, entry =>
            entry.LogLevel == LogLevel.Error &&
            entry.Exception is InvalidOperationException ioe &&
            ioe.Message == "test error" &&
            entry.Message.Contains("requestId=1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RegistryHandlerThrows_LogsRpcServiceAndMethodNames()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var logger = new TestLogger();
        var registry = new RpcServiceRegistry();
        registry.Register(
            1,
            1,
            (session, req, ct) => throw new InvalidOperationException("diagnostic failure"),
            serviceName: "Game.Contracts.ILoginService",
            methodName: "LoginAsync");
        var server = new RpcSession(
            serverTransport,
            serializer,
            registry,
            connectionId: "gateway-session",
            ownsTransport: false,
            keepAlive: null,
            logger: logger);

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 2,
            ServiceId = 1,
            MethodId = 1,
            Payload = Array.Empty<byte>()
        }));

        using var resp = await ReceiveResponseAsync(clientTransport);

        await server.StopAsync();
        await clientTransport.DisposeAsync();

        Assert.Equal(RpcStatus.InternalError, resp.Status);
        var entry = Assert.Single(logger.Entries, entry => entry.LogLevel == LogLevel.Error);
        Assert.Contains("Game.Contracts.ILoginService.LoginAsync", entry.Message, StringComparison.Ordinal);
        Assert.Contains("serviceId=1 methodId=1", entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gateway-session", entry.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Contains(logger.Entries, completed =>
            completed.LogLevel == LogLevel.Warning &&
            completed.Message.Contains("RPC request completed Game.Contracts.ILoginService.LoginAsync", StringComparison.Ordinal) &&
            completed.Message.Contains("status=InternalError", StringComparison.Ordinal));
    }

    [Fact]
    public void RegistryRegister_DuplicateMethod_Throws()
    {
        var registry = new RpcServiceRegistry();
        registry.Register(1, 1, static (_, _, _) =>
            new ValueTask<RpcServerResponse>(RpcServerResponse.Encode(
                1,
                RpcStatus.Ok,
                ReadOnlyMemory<byte>.Empty)));

        var error = Assert.Throws<InvalidOperationException>(() =>
            registry.Register(1, 1, static (_, _, _) =>
                new ValueTask<RpcServerResponse>(RpcServerResponse.Encode(
                    1,
                    RpcStatus.Ok,
                    ReadOnlyMemory<byte>.Empty))));

        Assert.Contains("1:1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TypedRegistration_OwnsSerializationActivationAndResponseEncoding()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new DestinationTrackingRpcSerializer();
        var registry = new RpcServiceRegistry();
        var factoryCalls = 0;
        string? activatedConnectionId = null;
        TypedTestService? activatedService = null;

        var service = registry.RegisterPerConnection<TypedTestService>(
            8,
            (connection, _) =>
            {
                Interlocked.Increment(ref factoryCalls);
                activatedConnectionId = connection.ConnectionId;
                activatedService = new TypedTestService();
                return activatedService;
            },
            serviceName: "TypedTestService");
        service.Register<TypedTestRequest, TypedTestResponse>(
            3,
            static (implementation, request, cancellationToken) =>
                implementation.ExecuteAsync(request, cancellationToken),
            methodName: "ExecuteAsync");

        var server = TestRpcSession.Create(
            serverTransport,
            serializer,
            ownsTransport: false,
            registry: registry,
            connectionId: "typed-connection");
        await server.StartAsync();
        await clientTransport.ConnectAsync();

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 4,
            ServiceId = 8,
            MethodId = 3,
            Payload = SerializeBytes(serializer, new TypedTestRequest { Value = 41 })
        }));

        using var response = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.Ok, response.Status);
        Assert.Equal(42, serializer.Deserialize<TypedTestResponse>(response.Payload).Value);
        Assert.Equal(1, serializer.EnvelopeWriteCount);
        Assert.Equal(1, factoryCalls);
        Assert.Equal("typed-connection", activatedConnectionId);

        await server.StopAsync();
        Assert.Equal(1, activatedService!.DisposeCount);

        await server.StopAsync();
        Assert.Equal(1, activatedService.DisposeCount);
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task SingletonRegistration_RemainsCallerOwnedAfterSessionStops()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var implementation = new TypedTestService();
        var service = registry.RegisterSingleton(8, implementation, serviceName: "TypedTestService");
        service.Register<TypedTestRequest, TypedTestResponse>(
            3,
            static (instance, request, cancellationToken) =>
                instance.ExecuteAsync(request, cancellationToken),
            methodName: "ExecuteAsync");

        var server = TestRpcSession.Create(
            serverTransport,
            serializer,
            ownsTransport: false,
            registry: registry,
            connectionId: "singleton-connection");
        await server.StartAsync();
        await clientTransport.ConnectAsync();
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 6,
            ServiceId = 8,
            MethodId = 3,
            Payload = SerializeBytes(serializer, new TypedTestRequest { Value = 1 })
        }));

        using var response = await ReceiveResponseAsync(clientTransport);
        Assert.Equal(RpcStatus.Ok, response.Status);

        await server.StopAsync();

        Assert.Equal(0, implementation.DisposeCount);
        await implementation.DisposeAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task TypedRegistration_DisposesPerConnectionServiceAfterInflightRequestsDrain()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var implementation = new BlockingTypedTestService();
        var service = registry.RegisterPerConnection(
            8,
            (_, _) => implementation,
            serviceName: "BlockingTypedTestService");
        service.Register<TypedTestRequest, TypedTestResponse>(
            3,
            static (instance, request, cancellationToken) =>
                instance.ExecuteAsync(request, cancellationToken),
            methodName: "ExecuteAsync");

        var server = TestRpcSession.Create(
            serverTransport,
            serializer,
            ownsTransport: false,
            registry: registry,
            connectionId: "drain-connection");
        await server.StartAsync();
        await clientTransport.ConnectAsync();
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 7,
            ServiceId = 8,
            MethodId = 3,
            Payload = SerializeBytes(serializer, new TypedTestRequest { Value = 1 })
        }));

        await implementation.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stopTask = server.StopAsync().AsTask();
        await Task.Yield();

        Assert.False(stopTask.IsCompleted);
        Assert.Equal(0, implementation.DisposeCount);

        implementation.Release.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, implementation.DisposeCount);
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task RawRegistration_OwnsResponseEnvelopeEncoding()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var registry = new RpcServiceRegistry();
        string? handledConnectionId = null;
        registry.RegisterRaw(
            9,
            4,
            (connection, _, payload, _) =>
            {
                handledConnectionId = connection.ConnectionId;
                return new ValueTask<RpcRawResult>(RpcRawResult.Ok(payload));
            },
            serviceName: "ControlService",
            methodName: "Echo");

        var server = TestRpcSession.Create(
            serverTransport,
            new JsonRpcSerializer(),
            ownsTransport: false,
            registry: registry,
            connectionId: "raw-connection");
        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var payload = new byte[] { 1, 2, 3 };
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 5,
            ServiceId = 9,
            MethodId = 4,
            Payload = payload
        }));

        using var response = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.Ok, response.Status);
        Assert.Equal(payload, response.Payload.ToArray());
        Assert.Equal("raw-connection", handledConnectionId);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task RawWriterRegistration_writes_directly_into_the_response_envelope()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var registry = new RpcServiceRegistry();
        registry.RegisterRawWriter(
            9,
            5,
            (_, _, payload, response, _) =>
            {
                var target = response.GetSpan(payload.Length);
                payload.Span.CopyTo(target);
                response.Advance(payload.Length);
                return ValueTask.CompletedTask;
            },
            serviceName: "ControlService",
            methodName: "EchoWriter");

        var server = TestRpcSession.Create(
            serverTransport,
            new JsonRpcSerializer(),
            ownsTransport: false,
            registry: registry,
            connectionId: "raw-writer-connection");
        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var payload = new byte[] { 1, 2, 3 };
        using var request = RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 6,
            ServiceId = 9,
            MethodId = 5,
            Payload = payload
        });
        await clientTransport.SendFrameAsync(request.Memory);

        using var response = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(RpcStatus.Ok, response.Status);
        Assert.Equal(payload, response.Payload.ToArray());

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public void RegisterPerConnection_DuplicateService_Throws()
    {
        var registry = new RpcServiceRegistry();
        registry.RegisterPerConnection<object>(1, static (_, _) => new object());

        var error = Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterPerConnection<object>(1, static (_, _) => new object()));

        Assert.Contains("service 1", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartAsync_CalledTwice_Throws()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);

        await server.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync().AsTask());

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_AfterStopOnSameSession_Throws()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);

        await server.StartAsync();
        await server.StopAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync().AsTask());

        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task StartAsync_AfterStopOnNewSession_Succeeds()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);

        await server.StartAsync();
        await server.StopAsync();

        LoopbackTransport.CreatePair(out var clientTransport2, out var serverTransport2);
        var server2 = TestRpcSession.Create(serverTransport2, serializer, ownsTransport: false);
        await server2.StartAsync();
        await server2.StopAsync();

        await clientTransport.DisposeAsync();
        await clientTransport2.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentRegistryRegistrationAndServe_Succeeds()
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
        await clientTransport.ConnectAsync();

        var registerTask = Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                registry.Register(100 + i, 1, (_, req, ct) =>
                    new ValueTask<RpcServerResponse>(
                        RpcServerResponse.Encode(
                            req.RequestId, RpcStatus.Ok, Array.Empty<byte>())));
            }
        });

        var callTask = Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                var reqEnv = new RpcRequestEnvelope
                {
                    RequestId = (uint)(i + 1),
                    ServiceId = 1,
                    MethodId = 1,
                    Payload = Array.Empty<byte>()
                };
                await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(reqEnv));
                using var resp = await ReceiveResponseAsync(clientTransport);
                Assert.Equal(RpcStatus.Ok, resp.Status);
            }
        });

        await Task.WhenAll(registerTask, callTask);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task SharedRegistry_CanServeMultipleConnections()
    {
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var handledConnections = 0;

        registry.Register(1, 1, (server, req, ct) =>
        {
            Interlocked.Increment(ref handledConnections);
            using var payload = server.Serializer.SerializeFrame(server.ConnectionId);
            return ValueTask.FromResult(RpcServerResponse.Encode(
                req.RequestId,
                RpcStatus.Ok,
                payload.Memory));
        });

        LoopbackTransport.CreatePair(out var clientTransport1, out var serverTransport1);
        LoopbackTransport.CreatePair(out var clientTransport2, out var serverTransport2);
        var server1 = TestRpcSession.Create(serverTransport1, serializer, ownsTransport: false, registry: registry);
        var server2 = TestRpcSession.Create(serverTransport2, serializer, ownsTransport: false, registry: registry);

        await server1.StartAsync();
        await server2.StartAsync();
        await clientTransport1.ConnectAsync();
        await clientTransport2.ConnectAsync();

        await clientTransport1.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = 1,
            MethodId = 1,
            Payload = Array.Empty<byte>()
        }));
        await clientTransport2.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 2,
            ServiceId = 1,
            MethodId = 1,
            Payload = Array.Empty<byte>()
        }));

        using var resp1 = await ReceiveResponseAsync(clientTransport1);
        using var resp2 = await ReceiveResponseAsync(clientTransport2);

        Assert.Equal(RpcStatus.Ok, resp1.Status);
        Assert.Equal(RpcStatus.Ok, resp2.Status);
        Assert.NotEqual(serializer.Deserialize<string>(resp1.Payload), serializer.Deserialize<string>(resp2.Payload));
        Assert.Equal(2, handledConnections);

        await server1.StopAsync();
        await server2.StopAsync();
        await clientTransport1.DisposeAsync();
        await clientTransport2.DisposeAsync();
    }

    [Fact]
    public async Task ServerLifetime_IndependentOfStartCancellationToken()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);

        registry.Register(1, 1, (_, req, ct) =>
            new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, Array.Empty<byte>())));

        using var startCts = new CancellationTokenSource();
        await server.StartAsync(startCts.Token);
        await clientTransport.ConnectAsync();

        startCts.Cancel();

        await Task.Delay(100);

        var reqEnv = new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = 1,
            MethodId = 1,
            Payload = Array.Empty<byte>()
        };
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(reqEnv));

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var resp = await ReceiveResponseAsync(clientTransport, readCts.Token);

        Assert.Equal(RpcStatus.Ok, resp.Status);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task ScopedServiceCache_IsPerConnectionAndClearedOnStop()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var server = TestRpcSession.Create(serverTransport, new JsonRpcSerializer(), ownsTransport: false);

        var first = server.GetOrAddScopedService(1, _ => new object());
        var second = server.GetOrAddScopedService(1, _ => new object());
        Assert.Same(first, second);

        await server.StopAsync();

        var third = server.GetOrAddScopedService(1, _ => new object());
        Assert.NotSame(first, third);

        await clientTransport.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task ScopedServiceCache_ConcurrentFirstAccess_InvokesFactoryExactlyOnce()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var server = TestRpcSession.Create(serverTransport, new JsonRpcSerializer(), ownsTransport: false);
        var factoryCalls = 0;
        using var start = new ManualResetEventSlim();

        var accesses = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return server.GetOrAddScopedService(7, _ =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    Thread.Sleep(10);
                    return new object();
                });
            }))
            .ToArray();

        start.Set();
        var services = await Task.WhenAll(accesses);

        Assert.Equal(1, factoryCalls);
        Assert.All(services, service => Assert.Same(services[0], service));

        await clientTransport.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public void Constructor_NullTransport_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new RpcSession(null!, new JsonRpcSerializer(), new RpcServiceRegistry(), "constructor-test", ownsTransport: false));
    }

    [Fact]
    public void Constructor_NullSerializer_Throws()
    {
        LoopbackTransport.CreatePair(out var client, out var server);
        Assert.Throws<ArgumentNullException>(() => new RpcSession(client, null!, new RpcServiceRegistry(), "constructor-test", ownsTransport: false));
    }

    [Fact]
    public async Task ConcurrentRequests_FastHandlerNotBlockedBySlowHandler()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false, registry: registry);

        registry.Register(1, 1, async (_, req, ct) =>
        {
            await Task.Delay(300, ct);
            return RpcServerResponse.Encode(req.RequestId, RpcStatus.Ok, Array.Empty<byte>());
        });

        registry.Register(1, 2, (_, req, ct) =>
            new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, Array.Empty<byte>())));

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var slowReq = new RpcRequestEnvelope { RequestId = 1, ServiceId = 1, MethodId = 1, Payload = Array.Empty<byte>() };
        var fastReq = new RpcRequestEnvelope { RequestId = 2, ServiceId = 1, MethodId = 2, Payload = Array.Empty<byte>() };

        var sw = Stopwatch.StartNew();
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(slowReq));
        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(fastReq));

        using var firstResp = await ReceiveResponseAsync(clientTransport);
        var fastResponseElapsed = sw.ElapsedMilliseconds;
        using var secondResp = await ReceiveResponseAsync(clientTransport);

        Assert.Equal(2u, firstResp.RequestId);
        Assert.Equal(1u, secondResp.RequestId);
        Assert.True(fastResponseElapsed < 250, $"Fast response was delayed: {fastResponseElapsed}ms");

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task SendNotificationAsync_ConcurrentCalls_AreSerializedOnTransport()
    {
        var transport = new ConcurrentSendDetectTransport();
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: false);

        var sends = Enumerable.Range(0, 24)
            .Select(i => server.SendNotificationAsync(1, 1, i).AsTask())
            .ToArray();

        await Task.WhenAll(sends);

        Assert.Equal(1, transport.MaxConcurrentSends);
        await server.DisposeAsync();
    }

    [Fact]
    public async Task RequestQueueLimit_RejectsRequestsBeyondBudget()
    {
        const int serviceId = 701;
        const int methodId = 702;
        var measurements =
            new ConcurrentQueue<(string Name, double Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == LakonaRpcServerTelemetry.MeterName)
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Enqueue((instrument.Name, value, tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Enqueue((instrument.Name, value, tags.ToArray())));
        listener.Start();

        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var releaseFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRequestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new RpcServiceRegistry();
        var server = new RpcSession(
            serverTransport,
            serializer,
            registry: registry,
            connectionId: "queue-limit-test",
            ownsTransport: false,
            keepAlive: null,
            logger: null,
            limits: new RpcServerLimits
            {
                MaxConcurrentRequestsPerSession = 1,
                MaxQueuedRequestsPerSession = 1,
                MaxPendingAcceptedConnections = 8
            });

        registry.Register(serviceId, methodId, async (_, req, ct) =>
        {
            firstRequestStarted.TrySetResult();
            await releaseFirstRequest.Task.WaitAsync(ct);
            return RpcServerResponse.Encode(req.RequestId, RpcStatus.Ok, Array.Empty<byte>());
        });

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = serviceId,
            MethodId = methodId,
            Payload = Array.Empty<byte>()
        }));

        await firstRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 2,
            ServiceId = serviceId,
            MethodId = methodId,
            Payload = Array.Empty<byte>()
        }));

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 3,
            ServiceId = serviceId,
            MethodId = methodId,
            Payload = Array.Empty<byte>()
        }));

        using var overloadResponse = await ReceiveResponseAsync(clientTransport);
        Assert.Equal(3u, overloadResponse.RequestId);
        Assert.Equal(RpcStatus.Overloaded, overloadResponse.Status);
        Assert.Contains("overloaded", overloadResponse.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        releaseFirstRequest.TrySetResult();

        using var remainingResponse1 = await ReceiveResponseAsync(clientTransport);
        using var remainingResponse2 = await ReceiveResponseAsync(clientTransport);
        var remainingResponses = new[]
        {
            (remainingResponse1.RequestId, remainingResponse1.Status),
            (remainingResponse2.RequestId, remainingResponse2.Status)
        }.OrderBy(response => response.RequestId).ToArray();

        Assert.Equal(1u, remainingResponses[0].RequestId);
        Assert.Equal(RpcStatus.Ok, remainingResponses[0].Status);
        Assert.Equal(2u, remainingResponses[1].RequestId);
        Assert.Equal(RpcStatus.Ok, remainingResponses[1].Status);

        var routeMeasurements = measurements
            .Where(measurement => measurement.Tags.Any(tag =>
                tag.Key == "lakona.rpc.service.id" && Equals(tag.Value, serviceId)))
            .ToArray();
        Assert.Equal(3, routeMeasurements.Count(measurement =>
            measurement.Name == "lakona.rpc.server.request.started"));
        Assert.Equal(2, routeMeasurements.Count(measurement =>
            measurement.Name == "lakona.rpc.server.request.queue.duration"));
        var outcomes = routeMeasurements
            .Where(measurement => measurement.Name == "lakona.rpc.server.request.outcome")
            .ToArray();
        Assert.Equal(3, outcomes.Length);
        Assert.All(outcomes, measurement => Assert.Contains(
            measurement.Tags,
            tag => tag.Key == "lakona.rpc.request.outcome" && Equals(tag.Value, "response")));
        Assert.Contains(outcomes, measurement => measurement.Tags.Any(tag =>
            tag.Key == "lakona.rpc.response.status_code"
            && Equals(tag.Value, (int)RpcStatus.Overloaded)));

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_DropsConnectionsBeyondQueueLimit()
    {
        var acceptor = new BurstConnectionAcceptor(3);
        var logger = new TestLogger();
        await using var bounded = new BoundedConnectionAcceptor(acceptor, 1, logger);

        await Task.Delay(100);

        var accepted = await bounded.AcceptAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);

        Assert.Equal(1, acceptor.ActiveTransportCount);
        Assert.Equal(2, acceptor.DisposedTransportCount);
        Assert.Contains(logger.Entries, entry =>
            entry.LogLevel == LogLevel.Warning &&
            entry.Message.Contains("pending accepted connection queue is full", StringComparison.OrdinalIgnoreCase));

        await accepted.Transport.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_notifies_listening_only_after_acceptor_is_created()
    {
        var acceptorReady = new TaskCompletionSource<IRpcConnectionAcceptor>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var builder = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .ConfigureServices(_ => { })
            .UseAcceptor(ct => new ValueTask<IRpcConnectionAcceptor>(
                acceptorReady.Task.WaitAsync(ct)))
            .UseServerLifecycleObserver(new ListeningObserver(listening));

        var run = builder.RunAsync(cts.Token).AsTask();

        Assert.False(listening.Task.IsCompleted);
        acceptorReady.SetResult(new BlockingConnectionAcceptor("test://ready"));
        Assert.Equal("test://ready", await listening.Task.WaitAsync(cts.Token));

        await cts.CancelAsync();
        await run;
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_DoesNotReturnDisconnectedQueuedConnection()
    {
        var staleTransport = new ToggleableConnectionTransport(initiallyConnected: false);
        var liveTransport = new ToggleableConnectionTransport(initiallyConnected: true);
        var acceptor = new StaticConnectionAcceptor(
            new RpcAcceptedConnection(staleTransport, "stale"),
            new RpcAcceptedConnection(liveTransport, "live"));
        var logger = new TestLogger();
        await using var bounded = new BoundedConnectionAcceptor(acceptor, 2, logger);

        await Task.Delay(100);

        var accepted = await bounded.AcceptAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);

        Assert.Same(liveTransport, accepted.Transport);
        Assert.Equal(1, staleTransport.DisposeCount);
        Assert.True(liveTransport.IsConnected);
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_DisposeUnblocksAnAcceptThatIgnoresCancellation()
    {
        var acceptor = new DisposeUnblocksConnectionAcceptor();
        var bounded = new BoundedConnectionAcceptor(acceptor, 1, new TestLogger());

        await acceptor.AcceptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await bounded.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(acceptor.Disposed.Task.IsCompleted);
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_AcceptFailurePropagatesOriginalException()
    {
        var expected = new InvalidOperationException("accept failed");
        var acceptor = new FaultingConnectionAcceptor(expected);
        var bounded = new BoundedConnectionAcceptor(acceptor, 1, new TestLogger());

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bounded.AcceptAsync().AsTask());

        Assert.Same(expected, actual);
        await bounded.DisposeAsync();
        Assert.Equal(1, acceptor.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_WhenConnectionAcceptorFaults_PropagatesOriginalException(bool cleanupFails)
    {
        var expected = new IOException("accept failed");
        var acceptor = new FaultingConnectionAcceptor(expected, cleanupFails ? new IOException("dispose failed") : null);
        var host = RpcServerHostBuilder.Create()
            .UseSerializer(new JsonRpcSerializer())
            .UseAcceptor(acceptor)
            .ConfigureServices(_ => { })
            .Build();

        var actual = await Assert.ThrowsAsync<IOException>(
            () => host.RunAsync().AsTask());

        Assert.Same(expected, actual);
        Assert.Equal(1, acceptor.DisposeCount);
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_AcceptFailureStillDrainsBufferedConnections()
    {
        var first = new ToggleableConnectionTransport(initiallyConnected: true);
        var second = new ToggleableConnectionTransport(initiallyConnected: true);
        var acceptor = new FaultingConnectionAcceptor(
            new InvalidOperationException("accept failed"),
            connections:
            [
                new RpcAcceptedConnection(first, "first"),
                new RpcAcceptedConnection(second, "second")
            ]);
        var bounded = new BoundedConnectionAcceptor(acceptor, 2, new TestLogger());

        await acceptor.Faulted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await bounded.DisposeAsync();

        Assert.Equal(1, acceptor.DisposeCount);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
    }

    [Fact]
    public async Task BoundedConnectionAcceptor_InnerDisposeFailureIsThrownAfterBufferedCleanup()
    {
        var expected = new InvalidOperationException("dispose failed");
        var buffered = new ToggleableConnectionTransport(initiallyConnected: true);
        var acceptor = new FaultingConnectionAcceptor(
            new InvalidOperationException("accept failed"),
            expected,
            new RpcAcceptedConnection(buffered, "buffered"));
        var bounded = new BoundedConnectionAcceptor(acceptor, 1, new TestLogger());

        await acceptor.Faulted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bounded.DisposeAsync().AsTask());

        Assert.Same(expected, actual);
        Assert.Equal(1, acceptor.DisposeCount);
        Assert.Equal(1, buffered.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteClose_ResetsServerStateAndRaisesDisconnected(bool firstReceiveFails)
    {
        var firstError = firstReceiveFails ? new IOException("First connection read failed.") : null;
        var transport = new ReconnectableEmptyFrameTransport(firstError);
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: false);

        var disconnects = new List<Exception?>();
        server.Disconnected += disconnects.Add;

        await server.StartAsync();
        await server.WaitForCompletionAsync();

        await server.StartAsync();
        await server.WaitForCompletionAsync();

        Assert.Equal(2, transport.ConnectCount);
        Assert.Collection(disconnects, error => Assert.Same(firstError, error), error => Assert.Null(error));

        await server.DisposeAsync();
    }

    [Fact]
    public async Task RemoteClose_CancelsInflightRequestAndCompletesSession()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new RpcServiceRegistry();
        var mapperCalls = 0;
        var server = new RpcSession(serverTransport, serializer, registry, "cancel-test", ownsTransport: false,
            serviceExceptionHandler: _ => Interlocked.Increment(ref mapperCalls));

        registry.RegisterSingleton(1, new object()).Register<int, int>(1, async (_, _, ct) =>
        {
            requestStarted.TrySetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                handlerCancelled.TrySetResult();
                throw;
            }

            return 0;
        });

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeRequest(new RpcRequestEnvelope
        {
            RequestId = 1,
            ServiceId = 1,
            MethodId = 1,
            Payload = SerializeBytes(serializer, 0)
        }));

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await clientTransport.DisposeAsync();

        await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await server.WaitForCompletionAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        await server.DisposeAsync();
        Assert.Equal(0, mapperCalls);
    }

    [Fact]
    public async Task DisposeAsync_WhenOwningTransport_DisposesTransportOnce()
    {
        var transport = new ConcurrentSendDetectTransport();
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: true);

        await server.DisposeAsync();
        await server.DisposeAsync();

        Assert.Equal(1, transport.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_DuringPendingReceive_Completes()
    {
        var transport = new IdleSessionTransport();
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: false);

        await server.StartAsync();

        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task SendNotificationAsync_WhenSendFails_PropagatesAndDisposeStillCompletes()
    {
        var transport = new ThrowingSendSessionTransport();
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: false);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.SendNotificationAsync(1, 1, "send-fail").AsTask());

        Assert.Equal("send failed", ex.Message);

        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task KeepAlivePing_ReceivesPong()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        var server = TestRpcSession.Create(serverTransport, serializer, ownsTransport: false);

        await server.StartAsync();
        await clientTransport.ConnectAsync();

        var ping = new RpcKeepAlivePingEnvelope
        {
            TimestampTicksUtc = DateTimeOffset.UtcNow.UtcTicks
        };

        await clientTransport.SendFrameAsync(RpcEnvelopeCodec.EncodeKeepAlivePing(ping));
        var frame = await clientTransport.ReceiveFrameAsync();
        var pong = RpcEnvelopeCodec.DecodeKeepAlivePong(frame.Span);

        Assert.Equal(ping.TimestampTicksUtc, pong.TimestampTicksUtc);

        await server.StopAsync();
        await clientTransport.DisposeAsync();
    }

    [Fact]
    public async Task KeepAliveTimeout_DisconnectsIdleSession()
    {
        var transport = new IdleSessionTransport();
        var server = new RpcSession(
            transport,
            new JsonRpcSerializer(),
            registry: new RpcServiceRegistry(),
            connectionId: "keepalive-test",
            ownsTransport: false,
            keepAlive: new RpcKeepAliveOptions
            {
                Enabled = true,
                Interval = TimeSpan.FromMilliseconds(40),
                Timeout = TimeSpan.FromMilliseconds(120),
                MeasureRtt = false
            });

        var disconnectedTcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Disconnected += ex => disconnectedTcs.TrySetResult(ex);

        await server.StartAsync();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var registration = timeoutCts.Token.Register(() => disconnectedTcs.TrySetCanceled());
        var error = await disconnectedTcs.Task;

        var timeout = Assert.IsType<TimeoutException>(error);
        Assert.Contains("keepalive", timeout.Message, StringComparison.OrdinalIgnoreCase);

        await server.DisposeAsync();
    }

    [Fact]
    public async Task KeepAlive_WithResponsiveIdleClient_KeepsSessionAlive()
    {
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        await using var observedTransport = new PongObservingTransport(serverTransport);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serializer = new JsonRpcSerializer();
        var registry = new RpcServiceRegistry();
        var server = new RpcSession(
            observedTransport,
            serializer,
            registry: registry,
            connectionId: "keepalive-responsive",
            ownsTransport: false,
            keepAlive: new RpcKeepAliveOptions
            {
                Enabled = true,
                Interval = TimeSpan.FromMilliseconds(40),
                Timeout = TimeSpan.FromSeconds(2),
                MeasureRtt = false
            });

        registry.Register(1, 1, (_, req, ct) =>
            new ValueTask<RpcServerResponse>(
                RpcServerResponse.Encode(
                    req.RequestId, RpcStatus.Ok, SerializeBytes(serializer, "alive"))));

        var disconnected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Disconnected += error => disconnected.TrySetResult(error);
        var client = new RpcClientRuntime(clientTransport, serializer);
        try
        {
            await client.StartAsync(deadline.Token);
            await server.StartAsync(deadline.Token);
            var heartbeat = await Task.WhenAny(observedTransport.ThreePongs.Task, disconnected.Task).WaitAsync(deadline.Token);
            Assert.Same(observedTransport.ThreePongs.Task, heartbeat);
            var call = client.CallAsync(new RpcMethod<string, string>(1, 1), string.Empty, deadline.Token).AsTask();
            Assert.Same(call, await Task.WhenAny(call, disconnected.Task).WaitAsync(deadline.Token));
            Assert.Equal("alive", await call);
            Assert.False(disconnected.Task.IsCompleted);
        }
        finally
        {
            deadline.Cancel();
            try { await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    private sealed class PongObservingTransport(ITransport inner) : ITransport
    {
        private int pongs;
        public TaskCompletionSource ThreePongs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsConnected => inner.IsConnected;
        public ValueTask ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) => inner.SendFrameAsync(frame, ct);
        public async ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            var frame = await inner.ReceiveFrameAsync(ct);
            if (!frame.IsEmpty && RpcEnvelopeCodec.PeekFrameType(frame.Span) == RpcFrameType.KeepAlivePong
                && Interlocked.Increment(ref pongs) == 3)
                ThreePongs.TrySetResult();
            return frame;
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_CancellationToken_TerminatesSessionWithActiveConnection()
    {
        // Regression: StartAsync creates a fresh CancellationTokenSource that is NOT linked
        // to the external ct passed to RunAsync/StartAsync. With a no-EOF transport (KCP/UDP),
        // cancelling the external ct has no effect on the internal LoopAsync — RunAsync hangs.
        var transport = new IdleSessionTransport();
        var server = TestRpcSession.Create(transport, new JsonRpcSerializer(), ownsTransport: false);

        using var cts = new CancellationTokenSource();
        var runTask = server.RunAsync(cts.Token).AsTask();

        await Task.Delay(100); // let the session loop block in ReceiveFrameAsync

        cts.Cancel();

        var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.True(completed == runTask,
            "RunAsync did not complete within 5 seconds after the CancellationToken was cancelled. " +
            "The internal CancellationTokenSource in StartAsync must be linked to the external ct.");
    }

    private sealed class ConcurrentSendDetectTransport : ITransport
    {
        private int _currentSends;
        private int _disposeCount;
        private int _maxConcurrentSends;

        public int MaxConcurrentSends => Volatile.Read(ref _maxConcurrentSends);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            var current = Interlocked.Increment(ref _currentSends);
            UpdateMaxConcurrentSends(current);

            await Task.Delay(5, ct);
            Interlocked.Decrement(ref _currentSends);
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return ValueTask.FromResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }

        private void UpdateMaxConcurrentSends(int value)
        {
            while (true)
            {
                var snapshot = MaxConcurrentSends;
                if (value <= snapshot)
                    return;

                if (Interlocked.CompareExchange(ref _maxConcurrentSends, value, snapshot) == snapshot)
                    return;
            }
        }
    }

    private static async Task<RpcResponseFrame> ReceiveResponseAsync(ITransport transport, CancellationToken ct = default)
    {
        using var frame = await transport.ReceiveFrameAsync(ct);
        return RpcEnvelopeCodec.DecodeResponse(frame);
    }

    private sealed class ReconnectableEmptyFrameTransport(IOException? firstError) : ITransport
    {
        public int ConnectCount { get; private set; }
        public bool IsConnected { get; private set; }

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            ConnectCount++;
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            if (ConnectCount == 1 && firstError is not null) throw firstError;
            return ValueTask.FromResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class IdleSessionTransport : ITransport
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

    private sealed class ThrowingSendSessionTransport : ITransport
    {
        public bool IsConnected { get; private set; } = true;

        public ValueTask ConnectAsync(CancellationToken ct = default)
        {
            IsConnected = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            throw new InvalidOperationException("send failed");
        }

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return ValueTask.FromResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BurstConnectionAcceptor : IRpcConnectionAcceptor
    {
        private readonly Queue<RpcAcceptedConnection> _connections;
        private int _activeTransportCount;
        private int _disposedTransportCount;

        public BurstConnectionAcceptor(int count)
        {
            _connections = new Queue<RpcAcceptedConnection>(count);
            for (var i = 0; i < count; i++)
            {
                var transport = new DisposableConnectionTransport(this);
                _connections.Enqueue(new RpcAcceptedConnection(transport, $"test-{i}"));
            }
            _activeTransportCount = count;
        }

        public int ActiveTransportCount => Volatile.Read(ref _activeTransportCount);

        public int DisposedTransportCount => Volatile.Read(ref _disposedTransportCount);

        public string ListenAddress => "test://burst";

        public ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (_connections.Count == 0)
                return ValueTask.FromCanceled<RpcAcceptedConnection>(ct.IsCancellationRequested ? ct : new CancellationToken(true));

            return ValueTask.FromResult(_connections.Dequeue());
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        private sealed class DisposableConnectionTransport : ITransport
        {
            private readonly BurstConnectionAcceptor _owner;
            private int _disposed;

            public DisposableConnectionTransport(BurstConnectionAcceptor owner)
            {
                _owner = owner;
            }

            public bool IsConnected => Volatile.Read(ref _disposed) == 0;

            public ValueTask ConnectAsync(CancellationToken ct = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
            {
                return ValueTask.FromResult(TransportFrame.Empty);
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return ValueTask.CompletedTask;

                Interlocked.Decrement(ref _owner._activeTransportCount);
                Interlocked.Increment(ref _owner._disposedTransportCount);
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class BlockingConnectionAcceptor(string listenAddress) : IRpcConnectionAcceptor
    {
        public string ListenAddress { get; } = listenAddress;

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new UnreachableException();
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DisposeUnblocksConnectionAcceptor : IRpcConnectionAcceptor
    {
        private readonly TaskCompletionSource<RpcAcceptedConnection> _acceptCompletion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public string ListenAddress => "test://dispose-unblocks";

        public TaskCompletionSource AcceptStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            AcceptStarted.TrySetResult();
            return await _acceptCompletion.Task;
        }

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            _acceptCompletion.TrySetCanceled();
            return default;
        }
    }

    private sealed class FaultingConnectionAcceptor : IRpcConnectionAcceptor
    {
        private readonly Queue<RpcAcceptedConnection> _connections;
        private readonly Exception _acceptFailure;
        private readonly Exception? _disposeFailure;
        private int _disposeCount;

        public FaultingConnectionAcceptor(
            Exception acceptFailure,
            Exception? disposeFailure = null,
            params RpcAcceptedConnection[] connections)
        {
            _acceptFailure = acceptFailure;
            _disposeFailure = disposeFailure;
            _connections = new Queue<RpcAcceptedConnection>(connections);
        }

        public string ListenAddress => "test://faulting";

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public TaskCompletionSource Faulted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (_connections.TryDequeue(out var connection))
                return connection;

            Faulted.TrySetResult();
            await Task.Yield();
            throw _acceptFailure;
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            if (_disposeFailure is not null)
                throw _disposeFailure;

            return default;
        }
    }

    private sealed class StaticConnectionAcceptor : IRpcConnectionAcceptor
    {
        private readonly Queue<RpcAcceptedConnection> _connections;

        public StaticConnectionAcceptor(params RpcAcceptedConnection[] connections)
        {
            _connections = new Queue<RpcAcceptedConnection>(connections);
        }

        public string ListenAddress => "test://static";

        public ValueTask<RpcAcceptedConnection> AcceptAsync(CancellationToken ct = default)
        {
            if (_connections.Count == 0)
                return ValueTask.FromCanceled<RpcAcceptedConnection>(ct.IsCancellationRequested ? ct : new CancellationToken(true));

            return ValueTask.FromResult(_connections.Dequeue());
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ToggleableConnectionTransport : ITransport
    {
        private int _disposeCount;

        public ToggleableConnectionTransport(bool initiallyConnected)
        {
            IsConnected = initiallyConnected;
        }

        public int DisposeCount => Volatile.Read(ref _disposeCount);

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

        public ValueTask<TransportFrame> ReceiveFrameAsync(CancellationToken ct = default)
        {
            return ValueTask.FromResult(TransportFrame.Empty);
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TypedTestService : IAsyncDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask<TypedTestResponse> ExecuteAsync(
            TypedTestRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<TypedTestResponse>(new TypedTestResponse
            {
                Value = request.Value + 1
            });
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return default;
        }
    }

    private sealed class BlockingTypedTestService : IAsyncDisposable
    {
        private int _disposeCount;

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public async ValueTask<TypedTestResponse> ExecuteAsync(
            TypedTestRequest request,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            return new TypedTestResponse { Value = request.Value + 1 };
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return default;
        }
    }

    private sealed class TypedTestRequest
    {
        public int Value { get; set; }
    }

    private sealed class TypedTestResponse
    {
        public int Value { get; set; }
    }

    private sealed class ListeningObserver(TaskCompletionSource<string> listening) : IRpcServerLifecycleObserver
    {
        public ValueTask OnListeningAsync(
            RpcServerListeningContext context,
            CancellationToken cancellationToken = default)
        {
            listening.TrySetResult(context.ListenAddress);
            return default;
        }
    }

    private sealed class TestLogger : ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull
        {
            return NullScope.Instance;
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
            Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        public sealed record LogEntry(LogLevel LogLevel, string Message, Exception? Exception);

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();

            public void Dispose()
            {
            }
        }
    }
}
