using System.Runtime.CompilerServices;
using Lakona.Game.Abstractions;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.ReliablePush;
using Lakona.Game.Server.Sessions;
using Lakona.Rpc.Server;
using Xunit;

namespace Lakona.Game.Server.Tests.Sessions;

public sealed class NotificationRetentionTests
{
    private static readonly GameSessionKey Target = new("player", "session");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Long_handlers_keep_delivery_outcomes_but_release_completed_payloads(bool failLast)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var sink = new Sink(failLast);
        await using var router = new ClientNotificationCommandRouter(sink,
            TestNotificationProfiles.JsonCommands(), capacityPerSession: 1);
        using var scope = new RpcResponsePublicationScope("connection");
        var payloads = new List<WeakReference>();
        try
        {
            for (byte index = 1; index <= 32; index++)
            {
                payloads.Add(Enqueue(router, index));
                if (index == 1)
                {
                    await sink.Entered.Task.WaitAsync(ct);
                    ForceCollection();
                    Assert.True(payloads[0].IsAlive);
                    sink.Release.TrySetResult();
                }
                await router.WaitForIdleAsync(Target, ct);
            }
            Assert.False(scope.IsClosed);
            Assert.Equal(0, router.QueueCount);
            Assert.Equal(Enumerable.Range(1, 32), sink.Values);
            ForceCollection();
            Assert.Equal(0, payloads.Count(p => p.IsAlive));
            if (failLast)
                await Assert.ThrowsAsync<InvalidOperationException>(() => scope.WaitAsync(ct).AsTask());
            else
                await scope.WaitAsync(ct);
            GC.KeepAlive(scope);
        }
        finally { sink.Release.TrySetResult(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Enqueue(ClientNotificationCommandRouter router, byte index)
    {
        var bytes = new byte[32 * 1024];
        bytes[0] = index;
        var status = index % 2 == 0
            ? router.EnqueueGenerated<object, byte[]>(Target, 1, 2, "notify", bytes)
            : router.Enqueue(new ClientNotificationCommand
            {
                OwnerKey = Target.OwnerKey, SessionId = Target.SessionId, Payload = bytes,
                CallbackContractType = "test", MethodName = "notify"
            });
        Assert.Equal(ClientNotificationStatus.Accepted, status);
        return new WeakReference(bytes);
    }

    private static void ForceCollection() =>
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);

    private sealed class Sink(bool failLast) : IReliablePushRuntime
    {
        public List<int> Values { get; } = [];
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<ClientNotificationStatus> PublishAsync(GameSessionKey session,
            ClientNotificationCommand command, CancellationToken cancellationToken = default) =>
            WriteAsync(command.Payload, cancellationToken);

        public ValueTask<ClientNotificationStatus> PublishGeneratedAsync<TCallback, TPayload>(
            GameSessionKey session, int serviceId, int methodId, string methodName, TPayload payload,
            CancellationToken cancellationToken = default) where TCallback : class =>
            WriteAsync(Assert.IsType<byte[]>(payload), cancellationToken);

        private async ValueTask<ClientNotificationStatus> WriteAsync(byte[] payload, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            Values.Add(payload[0]);
            return failLast && payload[0] == 32 ? ClientNotificationStatus.Failed : ClientNotificationStatus.Accepted;
        }

        public ValueTask<bool> TryReplayAsync(GameSessionKey session, string connectionId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
