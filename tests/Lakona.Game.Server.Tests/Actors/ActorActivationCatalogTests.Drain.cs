using Lakona.Game.Server.Actors;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class ActorActivationCatalogTests
{
    [Fact]
    public async Task Drain_rejects_new_and_waiting_writers_before_the_first_stop_hook_returns()
    {
        var token = TestContext.Current.CancellationToken;
        var hooks = new DrainHooks();
        await using var provider = CreateProvider(o => o.MailboxCapacity = 2, lifecycleDispatcher: hooks);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var lifecycle = provider.GetRequiredService<IActorActivationLifecycle>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var first = ActorId.From("drain/a");
        var second = ActorId.From("drain/b");
        await catalog.CreateAsync<HostedTestActor>(first, token);
        await catalog.CreateAsync<HostedTestActor>(second, token);
        var claim = Assert.IsType<ActorDirectoryRecord>(await directory.ResolveAsync(second, token));
        var dispatcher = (IActorActivationDispatcher)catalog;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpected = 0;
        ValueTask NewWork(IActor actor, CancellationToken ct)
        {
            Interlocked.Increment(ref unexpected);
            return default;
        }

        var running = catalog.AskAsync<HostedTestActor, int>(second, async (_, ct) =>
        {
            entered.TrySetResult();
            await resume.Task.WaitAsync(token);
            // Same-cell reentry completes the accepted turn without another mailbox write.
            return await catalog.AskAsync<HostedTestActor, int>(second, (actor, _) => actor.GetActivatedCountAsync(), ct);
        }, token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Task? drain = null;
        try
        {
            Assert.Equal(ActorTellResult.Accepted, catalog.TryTell<HostedTestActor>(second, (_, _) =>
            {
                queued.TrySetResult();
                return default;
            }, token));
            var waiting = catalog.TellAsync<HostedTestActor>(second, NewWork, token).AsTask();
            Assert.False(waiting.IsCompleted);
            drain = lifecycle.DrainAsync(token).AsTask();
            await hooks.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(ActorState.Draining, catalog.GetState(second));
            await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(ActorTellResult.ActorUnavailable, catalog.TryTell<HostedTestActor>(second, NewWork, token));
            Assert.Equal(ActorTellResult.ActorUnavailable, catalog.TryTell(typeof(HostedTestActor), second, NewWork, token));
            Assert.Equal(ActorTellResult.ActorUnavailable,
                dispatcher.TryTellExact(typeof(HostedTestActor), second, claim.ActivationId, NewWork, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.AskExactAsync(
                typeof(HostedTestActor), second, claim.ActivationId, (_, _) => default, token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AskAsync<HostedTestActor, int>(
                second, (_, _) => ValueTask.FromResult(42), token).AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.TellAsync(
                typeof(HostedTestActor), second, NewWork, token).AsTask());

            resume.TrySetResult();
            Assert.Equal(1, await running.WaitAsync(TimeSpan.FromSeconds(5), token));
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.False(drain.IsCompleted);
            Assert.NotNull(await directory.ResolveAsync(second, token));
        }
        finally
        {
            resume.TrySetResult();
            hooks.Release.TrySetResult();
            if (drain is not null) await drain.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        Assert.Equal(0, unexpected);
        Assert.Equal([first, second], hooks.Stopped);
        Assert.Null(await directory.ResolveAsync(second, token));
    }

    private sealed class DrainHooks(bool honorCancellation = false) : IActorLifecycleDispatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ActorId> Stopped { get; } = [];
        public bool HasStartHook(Type actorType) => false;
        public bool HasStopHook(Type actorType) => true;
        public ValueTask StartAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken) => default;

        public async ValueTask StopAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                if (honorCancellation) await Release.Task.WaitAsync(cancellationToken);
                else await Release.Task;
                Stopped.Add(actorId);
            }
            finally
            {
                Finished.TrySetResult();
            }
        }
    }
}
