using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Serializer.Json;
using Lakona.Rpc.Server;
using Lakona.Rpc.Transport.Loopback;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class ReliablePushRecoveryOrderingTests
{
    [Theory]
    [InlineData("cancel")]
    [InlineData("write")]
    [InlineData("replace")]
    public async Task Queued_confirmation_retries_failed_replay_only_for_the_original_binding(string failure)
    {
        var sessions = new InMemoryGameSessionRegistry();
        var key = await ResumeAsync(sessions);
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var callback = new RecordingCallback
        {
            BeforeSend = async (_, ct) =>
            {
                if (Interlocked.Increment(ref attempts) != 1) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(Guard, ct);
                if (failure == "write") throw new IOException("lost write");
            }
        };
        await using var connection = new TestCallbackConnection(sessions, "resumed", callback);
        var history = new PausedBuffer();
        var runtime = Runtime(sessions, connection, history);
        Assert.Equal(ClientNotificationStatus.Retained, await runtime.PublishAsync(key, Command(key), Token));
        var heartbeat = new GameHeartbeatService(sessions, runtime);
        var request = new GameHeartbeatRequest { SessionId = key.SessionId };
        var first = heartbeat.HeartbeatAsync("resumed", request, firstCancellation.Token).AsTask();
        Task<GameHeartbeatReply> second;
        try
        {
            await entered.Task.WaitAsync(Guard, Token);
            second = heartbeat.HeartbeatAsync("resumed", request, Token).AsTask();
            await history.SecondReplayQueued.Task.WaitAsync(Guard, Token);
            if (failure == "cancel") await firstCancellation.CancelAsync();
            if (failure == "replace")
            {
                await sessions.PrepareProfiledSessionBindingAsync(key, "new", "json", Token);
                await sessions.CommitSessionBindingAsync(key, "new", Token);
            }
        }
        finally { release.TrySetResult(); }

        if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Guard, Token));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Guard, Token));
        if (failure == "replace")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(Guard, Token));
            Assert.Equal(1, attempts);
            Assert.True(await sessions.IsReliableReplayPendingAsync(key, Token));
            return;
        }

        Assert.Equal(GameHeartbeatStatus.Ok, (await second.WaitAsync(Guard, Token)).Status);
        Assert.Equal(2, attempts);
        Assert.Equal([1L], callback.Sequences.ToArray());
        Assert.False(await sessions.IsReliableReplayPendingAsync(key, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overlapping_heartbeat_rpcs_never_reuse_a_completed_bindings_cursor(bool advanceHistory)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var sessions = new InMemoryGameSessionRegistry();
        var key = await ResumeAsync(sessions);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new RecordingCallback
        {
            BeforeSend = async (sequence, token) =>
            {
                if (sequence != 1) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using var connection = new TestCallbackConnection(sessions, "resumed", callback);
        var history = new PausedBuffer(1);
        var runtime = Runtime(sessions, connection, history);
        Assert.Equal(ClientNotificationStatus.Retained, await runtime.PublishAsync(key, Command(key), ct));

        // Use the actual request binder and wire codec on one already established session.
        await using var services = new ServiceCollection()
            .AddTestEndpointRuntimes()
            .AddSingleton(LakonaRpcServiceCatalog.FromTypes([]))
            .AddSingleton<IGameHeartbeatService>(new GameHeartbeatService(sessions, runtime))
            .BuildServiceProvider();
        var endpoint = new LakonaGameEndpointOptions { Transport = "tcp", Serializer = "json", RpcServices = [] };
        var builder = RpcServerHostBuilder.Create();
        new LakonaEndpointRpcServerConfigurator(endpoint).Configure(
            new LakonaGameServerRpcContext("test", endpoint, builder, services, [], ct));
        LoopbackTransport.CreatePair(out var clientTransport, out var serverTransport);
        var serializer = new JsonRpcSerializer();
        await using var server = TestRpcSession.Create(serverTransport, serializer, true, builder.ServiceRegistry, "resumed");
        await using var client = new RpcClientRuntime(clientTransport, serializer);
        await server.StartAsync(ct);
        await client.StartAsync(ct);

        var first = ConfirmAsync();
        Task<ClientNotificationStatus>? live = null;
        Task<GameHeartbeatStatus> second;
        try
        {
            await entered.Task.WaitAsync(ct);
            if (advanceHistory)
            {
                live = runtime.PublishAsync(key, Command(key), ct).AsTask();
                Assert.False(live.IsCompleted);
            }
            second = ConfirmAsync();
            await history.SecondReplayQueued.Task.WaitAsync(ct);
            Assert.False(second.IsCompleted);
        }
        finally { release.TrySetResult(); }

        Assert.Equal(GameHeartbeatStatus.Ok, await first.WaitAsync(ct));
        if (live is not null) Assert.Equal(ClientNotificationStatus.Accepted, await live.WaitAsync(ct));
        Assert.Equal(GameHeartbeatStatus.Ok, await second.WaitAsync(ct));
        Assert.Equal(GameHeartbeatStatus.Ok, await ConfirmAsync().WaitAsync(ct));
        Assert.Equal(advanceHistory ? new long[] { 1, 2 } : new long[] { 1 }, callback.Sequences.ToArray());
        Assert.False(await sessions.IsReliableReplayPendingAsync(key, ct));

        async Task<GameHeartbeatStatus> ConfirmAsync()
        {
            var request = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest { SessionId = key.SessionId });
            using var response = await client.CallRawAsync(GameHeartbeatRpcIds.ServiceId, GameHeartbeatRpcIds.HeartbeatMethodId, request, ct);
            return LakonaInternalCodec.DecodeGameHeartbeatReply(response.Memory).Status;
        }
    }
}
