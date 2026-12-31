using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Actors.Internal;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Tests.Actors;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests;

public sealed partial class HotfixActorClusterHandlerTests
{
    [Theory]
    [InlineData(true, "timer")]
    [InlineData(true, "clock")]
    [InlineData(true, "caller")]
    [InlineData(false, "timer")]
    [InlineData(false, "clock")]
    [InlineData(true, "queued")]
    [InlineData(true, "live")]
    [InlineData(false, "live")]
    public async Task Receiver_deadline_bounds_admission_but_never_withdraws_a_turn(bool tell, string phase)
    {
        var ct = TestContext.Current.CancellationToken;
        var actorId = ActorId.From("user/1");
        var route = CreateLocation();
        var identity = TestLocalIdentity.Observed(route.NodeReference);
        var time = new ManualDeadlineTimeProvider();
        var gate = new DistributedWorkAdmissionGate();
        gate.Open();
        var snapshot = CreateSnapshot(CreatePingDescriptor(), additional: CreateNotifyDescriptor());
        var accessor = new AdmissionRuntimeAccessor(snapshot);
        await using var services = new ServiceCollection()
            .AddSingleton(identity)
            .AddLakonaGameServerActors()
            .AddSingleton<IActorDirectory, TestActorDirectory>()
            .AddSingleton<IActorDirectoryCache, InMemoryActorDirectoryCache>()
            .AddSingleton<IDistributedWorkAdmissionGate>(gate)
            .AddSingleton<IHotfixRuntimeAccessor>(accessor)
            .BuildServiceProvider();
        var catalog = services.GetRequiredService<ActorActivationCatalog>();
        await catalog.CreateAsync<TestActor>(actorId, ct);
        var record = await services.GetRequiredService<IActorDirectory>().ResolveAsync(actorId, ct);
        var handler = new HotfixActorClusterHandler(catalog, identity, MembershipFor(route.Endpoint), services,
            timeProvider: time);
        var invocation = tell
            ? CreateInvocation(CreateNotifyDescriptor().MethodId, new NotifyRequest { Value = phase })
            : CreateInvocation<PingRequest, PingReply>(CreatePingDescriptor().MethodId, new PingRequest { Value = phase });
        var turns = 0;
        await catalog.TellAsync<TestActor>(actorId, (actor, _) =>
        {
            actor.OnTurn = _ => { Interlocked.Increment(ref turns); return default; };
            return default;
        }, ct);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = Task.CompletedTask;
        if (phase == "queued")
        {
            blocker = catalog.TellAsync<TestActor>(actorId, async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;
            }, ct).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        var ttl = TimeSpan.FromSeconds(10);
        using var request = ClusterActorWireCodec.EncodeRequest(invocation.WithActivation(record!), route, ttl);
        accessor.BeforeAcquire = phase switch
        {
            "timer" => time.Expire,
            "clock" => () => time.AdvanceWithoutFiring(ttl),
            "caller" => caller.Cancel,
            _ => null
        };
        try
        {
            var call = handler.HandleActorRpcAsync(request.Memory, tell, caller.Token).AsTask();
            if (phase == "caller" || !tell && phase != "live")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            }
            else
            {
                using var response = await call.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var reply = ClusterActorWireCodec.DecodeReply(response.Memory);
                if (phase is "timer" or "clock")
                {
                    Assert.Equal(RemoteActorStatus.Expired, reply.Status);
                    Assert.Equal(RemoteActorRetrySafety.DefinitelyNotExecuted, reply.RetrySafety);
                }
                else Assert.Equal(tell ? RemoteActorStatus.Accepted : RemoteActorStatus.Replied, reply.Status);
            }

            if (phase == "queued")
            {
                time.AdvanceWithoutFiring(ttl);
                await caller.CancelAsync();
                Assert.Equal(0, Volatile.Read(ref turns));
            }
            var drain = gate.CloseAndDrainAsync(TimeSpan.FromSeconds(5), ct).AsTask();
            if (phase == "queued") Assert.False(drain.IsCompleted);
            release.TrySetResult();
            Assert.True(await drain);
            await catalog.TellAsync<TestActor>(actorId, static (_, _) => default, ct);
            Assert.Equal(phase is "queued" or "live" ? 1 : 0, Volatile.Read(ref turns));
        }
        finally
        {
            release.TrySetResult();
            await blocker;
            await snapshot.RetireAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expired_mailbox_admission_returns_the_reserved_slot(bool tell)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualDeadlineTimeProvider();
        var ttl = TimeSpan.FromSeconds(1);
        var deadline = new ActorAdmissionDeadline(clock, ttl);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiredAdmission = new ActorWorkAdmission(null, default);
        var executed = new List<string>();
        var mailbox = new ActorMailbox(ActorId.From("capacity"), typeof(TestActor), 1, null,
            async work =>
            {
                executed.Add((string)work.State);
                if ((string)work.State == "hold")
                {
                    entered.TrySetResult();
                    await release.Task;
                }
                return null;
            }, static () => null, static _ => { }, new ActorRuntimeDiagnosticsPublisher(new ActorRuntimeOptions()), ct);
        mailbox.OpenAdmission();
        static ActorWorkItem Work(string id, ActorWorkAdmission? accepted = null) =>
            new(static (_, _, _) => default, id, CancellationToken.None, accepted);
        try
        {
            var expired = Work("expired", expiredAdmission);
            if (tell)
            {
                clock.AdvanceWithoutFiring(ttl);
                Assert.ThrowsAny<OperationCanceledException>(() => mailbox.TryPost(expired, ct, deadline));
            }
            else
            {
                Assert.Equal(ActorTellResult.Accepted, mailbox.TryPost(Work("hold"), ct));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var call = mailbox.CallAsync(expired, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), ct,
                    deadline: deadline).AsTask();
                Assert.False(call.IsCompleted);
                clock.AdvanceWithoutFiring(ttl);
                release.TrySetResult();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            }
            Assert.False(expiredAdmission.WasAccepted);
            Assert.Equal(ActorTellResult.Accepted, mailbox.TryPost(Work("next"), ct));
        }
        finally
        {
            release.TrySetResult();
            await mailbox.RequestStopAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        Assert.Equal(tell ? new[] { "next" } : ["hold", "next"], executed);
        Assert.Equal(executed.Count, mailbox.GetMetrics().EnqueuedCount);
        Assert.Equal(0, mailbox.GetMetrics().QueuedCount);
    }

    private sealed class AdmissionRuntimeAccessor(HotfixRuntimeSnapshot snapshot) : IHotfixRuntimeAccessor
    {
        public Action? BeforeAcquire;
        public HotfixRuntimeSnapshot Current
        {
            get
            {
                Interlocked.Exchange(ref BeforeAcquire, null)?.Invoke();
                return snapshot;
            }
        }
    }
}
