using Lakona.Game.Server.Actors;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class ActorActivationCatalogTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Destroy_retry_keeps_one_completed_stop_per_activation(
        bool cancelCaller, bool retryWhileRunning)
    {
        var token = TestContext.Current.CancellationToken;
        var hooks = new DrainHooks();
        await using var provider = CreateProvider(lifecycleDispatcher: hooks);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var options = provider.GetRequiredService<ActorRuntimeOptions>();
        var id = ActorId.From("destroy/retry");
        await catalog.CreateAsync<HostedTestActor>(id, token);
        var claim = Assert.IsType<ActorDirectoryRecord>(await directory.ResolveAsync(id, token));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!cancelCaller) options.DeactivationTimeout = TimeSpan.FromMilliseconds(500);

        Task? retry = null;
        try
        {
            var destroy = catalog.DestroyAsync<HostedTestActor>(id, caller.Token).AsTask();
            await hooks.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (cancelCaller) await caller.CancelAsync();
            await Assert.ThrowsAsync<ActorHostingStopException>(() => destroy.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.Equal(ActorState.Draining, catalog.GetState(id));
            Assert.Equal(claim, await directory.ResolveAsync(id, token));
            options.DeactivationTimeout = TimeSpan.FromSeconds(5);
            if (retryWhileRunning)
            {
                retry = catalog.DestroyExactAsync<HostedTestActor>(
                    id, claim.OwnerReference, claim.ActivationId, token).AsTask();
                Assert.False(retry.IsCompleted);
                Assert.Empty(hooks.Stopped);
                Assert.Equal(claim, await directory.ResolveAsync(id, token));
            }
        }
        finally
        {
            hooks.Release.TrySetResult();
        }

        await hooks.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        if (retry is null)
            await catalog.DestroyAsync<HostedTestActor>(id, token);
        else
            await retry.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal([id], hooks.Stopped);
        Assert.Null(await directory.ResolveAsync(id, token));

        await catalog.CreateAsync<HostedTestActor>(id, token);
        await catalog.DestroyAsync<HostedTestActor>(id, token);
        Assert.Equal([id, id], hooks.Stopped);
    }

    [Fact]
    public async Task Destroy_retry_resumes_cleanup_after_a_hook_acknowledges_cancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var hooks = new DrainHooks(honorCancellation: true);
        await using var provider = CreateProvider(lifecycleDispatcher: hooks);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var id = ActorId.From("destroy/interrupted");
        await catalog.CreateAsync<HostedTestActor>(id, token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var destroy = catalog.DestroyAsync<HostedTestActor>(id, caller.Token).AsTask();
            await hooks.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await caller.CancelAsync();
            await Assert.ThrowsAsync<ActorHostingStopException>(() => destroy.WaitAsync(TimeSpan.FromSeconds(5), token));
            await hooks.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Empty(hooks.Stopped);
        }
        finally
        {
            hooks.Release.TrySetResult();
        }

        await catalog.DestroyAsync<HostedTestActor>(id, token);
        Assert.Equal([id], hooks.Stopped);
    }

    [Fact]
    public async Task Destroy_retry_runs_stop_when_first_wait_was_cancelled_before_entry()
    {
        var token = TestContext.Current.CancellationToken;
        var hooks = new DrainHooks();
        hooks.Release.TrySetResult();
        await using var provider = CreateProvider(lifecycleDispatcher: hooks);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var id = ActorId.From("destroy/before-entry");
        await catalog.CreateAsync<HostedTestActor>(id, token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = catalog.AskAsync<HostedTestActor, int>(id, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return 1;
        }, token).AsTask();

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var destroy = catalog.DestroyAsync<HostedTestActor>(id, caller.Token).AsTask();
            Assert.Equal(ActorState.Draining, catalog.GetState(id));
            await caller.CancelAsync();
            await Assert.ThrowsAsync<ActorHostingStopException>(() => destroy.WaitAsync(TimeSpan.FromSeconds(5), token));
            Assert.False(hooks.Entered.Task.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(1, await call.WaitAsync(TimeSpan.FromSeconds(5), token));
        await catalog.DestroyAsync<HostedTestActor>(id, token);
        Assert.Equal([id], hooks.Stopped);
    }
}
