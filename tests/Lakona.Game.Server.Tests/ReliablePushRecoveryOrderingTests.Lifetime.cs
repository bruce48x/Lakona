using Lakona.Game.Abstractions;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Serializer.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class ReliablePushRecoveryOrderingTests
{
    [Theory]
    [InlineData("terminate", false)]
    [InlineData("terminate", true)]
    [InlineData("forget", false)]
    [InlineData("forget", true)]
    [InlineData("expire", false)]
    [InlineData("expire", true)]
    [InlineData("deadline", false)]
    [InlineData("disconnected", false)]
    public async Task Late_encoded_publish_needs_a_live_or_resumable_session(string transition, bool previousRecord)
    {
        var clock = new SessionClock();
        var window = TimeSpan.FromMinutes(1);
        var sessions = new InMemoryGameSessionRegistry(new LakonaGameHostingOptions
        {
            Sessions = new LakonaSessionHostingOptions { ResumeWindow = window }
        }, clock);
        var a = await StartReliableAsync(sessions, "a");
        var b = await StartReliableAsync(sessions, "b");
        var callback = new RecordingCallback();
        await using var connection = new TestCallbackConnection(sessions, "a", callback);
        await using var other = new TestCallbackConnection(sessions, "b", new RecordingCallback());
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions
        {
            // Each command fits on its own, but the two histories cannot coexist.
            MaxPendingBytesPerProcess = checked((int)ClientNotificationSize.RetainedBytes(Command(a)) + 192)
        });
        var cleanup = new ReliablePushSessionLifecycleHandler(history);
        using var profiles = new GameSessionNotificationProfileLookup(sessions);
        using var owner = new LakonaEndpointSerializerOwner();
        var runtime = new ReliablePushRuntime(history, new LocalClientNotificationCommandDispatcher(connection.Resolver, sessions),
            sessions, new ClientNotificationCommandFactory(profiles,
                new LakonaEndpointRuntimeRegistry(new LakonaEndpointRegistrations([], [new("json", static () => new JsonRpcSerializer())]), owner)));
        if (previousRecord)
            Assert.Equal(ClientNotificationStatus.Accepted, await runtime.PublishAsync(a, Command(a), Token));

        using var payload = new PausedPayload();
        var publish = Task.Run(async () => await runtime.PublishGeneratedAsync<RecordingCallback, PausedPayload>(
            a, 1, 2, "Notify", payload, Token), Token);
        try
        {
            await payload.Encoding.Task.WaitAsync(Guard, Token);
            if (transition is "terminate" or "forget")
            {
                var notice = new SessionTerminationNotice(SessionTerminationReason.Policy);
                var retain = transition == "terminate";
                await sessions.MarkSessionTerminatedAsync(a, notice, retain, Token);
                await cleanup.OnSessionTerminatedAsync(new GameSessionTerminationContext(a, notice, retain), Token);
            }
            else
            {
                await sessions.MarkSessionDisconnectedAsync(a, "a", Token);
                if (transition != "disconnected") clock.Now += window;
                if (transition == "expire")
                {
                    using var sweeper = new GameSessionCleanupHostedService(sessions, new InMemoryGameSessionResumeTicketStore(),
                        new SessionCleanupOptions(), [cleanup], NullLogger<GameSessionCleanupHostedService>.Instance, clock);
                    await sweeper.CleanupOnceAsync(Token);
                }
            }

            var otherRuntime = Runtime(sessions, other, history);
            Assert.Equal(ClientNotificationStatus.Accepted, await otherRuntime.PublishAsync(b, Command(b), Token));
            Assert.True(history.CanReplayFrom(b, 1));
            Assert.True(history.CanReplayFrom(b, 0));
        }
        finally { payload.Continue.Set(); }

        var status = await publish.WaitAsync(Guard, Token);
        var resumable = transition == "disconnected";
        Assert.Equal(!resumable, history.CanReplayFrom(b, 0));
        Assert.Equal(resumable, history.CanReplayFrom(a, 1));
        Assert.Equal(resumable ? ClientNotificationStatus.CallbackUnavailable : ClientNotificationStatus.Failed, status);
        Assert.Equal(previousRecord ? 1 : 0, callback.Sequences.Count);
        Assert.Equal(resumable ? 2 : 1, history.StreamCount);
    }

    [Fact]
    public async Task Already_encoded_command_waiting_for_a_live_send_cannot_publish_after_termination()
    {
        var sessions = new InMemoryGameSessionRegistry();
        var key = await StartReliableAsync(sessions, "a");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new RecordingCallback
        {
            BeforeSend = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Guard, token);
            }
        };
        await using var connection = new TestCallbackConnection(sessions, "a", callback);
        var history = new ReliablePushReplayBuffer(new ReliablePushOptions());
        var runtime = Runtime(sessions, connection, history);
        var first = runtime.PublishAsync(key, Command(key), Token).AsTask();
        Task<ClientNotificationStatus> late;
        try
        {
            await entered.Task.WaitAsync(Guard, Token);
            late = runtime.PublishAsync(key, Command(key), Token).AsTask();
            Assert.False(late.IsCompleted);
            await sessions.MarkSessionTerminatedAsync(key, new SessionTerminationNotice(SessionTerminationReason.Policy), true, Token);
        }
        finally { release.TrySetResult(); }

        Assert.Equal(ClientNotificationStatus.Accepted, await first.WaitAsync(Guard, Token));
        Assert.Equal(ClientNotificationStatus.Failed, await late.WaitAsync(Guard, Token));
        // Deliberately defer lifecycle cleanup. Termination is authoritative even before removal.
        Assert.True(history.CanReplayFrom(key, 1));
        Assert.False(history.CanReplayFrom(key, 2));
        Assert.Equal([1L], callback.Sequences.ToArray());
        await history.RemoveAsync(key, Token);
        Assert.Equal(0, history.StreamCount);
    }

    private static async Task<GameSessionKey> StartReliableAsync(InMemoryGameSessionRegistry sessions, string id)
    {
        var key = await sessions.StartNewSessionAsync("owner", Token);
        await sessions.SetReliablePushPolicyAsync(key, true, Token);
        await sessions.PrepareProfiledSessionBindingAsync(key, id, "json", Token);
        await sessions.CommitSessionBindingAsync(key, id, Token);
        return key;
    }

    private sealed class SessionClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PausedPayload : IDisposable
    {
        internal TaskCompletionSource Encoding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ManualResetEventSlim Continue { get; } = new();
        public int Value
        {
            get
            {
                Encoding.TrySetResult();
                if (!Continue.Wait(Guard, Token)) throw new TimeoutException("Test did not release serialization.");
                return 42;
            }
        }

        public void Dispose() => Continue.Dispose();
    }
}
