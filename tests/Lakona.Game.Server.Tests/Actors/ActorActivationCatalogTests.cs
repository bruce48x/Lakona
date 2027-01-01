using Lakona.Game.Server.TestingSupport;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Actors;
using Lakona.Game.Cluster.Membership;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Scanning;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GameActor = Lakona.Game.Server.Actors.Actor;

namespace Lakona.Game.Server.Tests.Actors;

public sealed partial class ActorActivationCatalogTests
{
    private static readonly NodeId LocalNode = new("node-a");
    private static readonly NodeId RemoteNode = new("node-b");
    private static readonly ClusterIncarnationId TestCluster = new(
        Guid.Parse("90000000-0000-0000-0000-000000000000"));
    private static readonly NodeReference LocalReference = new(
        TestCluster,
        LocalNode,
        new NodeIncarnationId(Guid.Parse("90000001-0000-0000-0000-000000000000")));
    private static readonly NodeReference RemoteReference = new(
        TestCluster,
        RemoteNode,
        new NodeIncarnationId(Guid.Parse("90000002-0000-0000-0000-000000000000")));

    [Fact]
    public async Task CreateAsync_registers_directory_creates_local_actor_and_sets_cache()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/create");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        var record = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(LocalNode, record.Node);
        Assert.True(cache.TryGet(actorId, out var cachedNode));
        Assert.Equal(LocalNode, cachedNode);

        var activated = await runtime.AskAsync<HostedTestActor, int>(
            actorId,
            static async (actor, _) => await actor.GetActivatedCountAsync(),
            cancellationToken);
        Assert.Equal(1, activated);

        var activationId = await runtime.AskAsync<HostedTestActor, ActorActivationId>(
            actorId,
            static (actor, _) => new ValueTask<ActorActivationId>(actor.Context.ActivationId),
            cancellationToken);
        Assert.NotEqual(default, activationId);
        Assert.Equal(record.ActivationId, activationId);
    }

    [Fact]
    public async Task CreateAsync_runs_actor_start_hook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new RecordingActorLifecycleDispatcher();
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/start-hook");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Equal([("start", actorId.Value, typeof(HostedTestActor))], dispatcher.Events);
    }

    [Fact]
    public async Task Activation_is_not_valid_until_actor_start_completes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new BlockingStartActorLifecycleDispatcher();
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("catalog/activating");

        var activation = catalog.CreateAsync<HostedTestActor>(actorId, cancellationToken).AsTask();
        await dispatcher.Entered.Task.WaitAsync(cancellationToken);

        Assert.Equal(ActorActivationState.Activating, catalog.GetActivationState(actorId));
        Assert.Contains(
            provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims(),
            record => record.ActorId == actorId);
        await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
            await catalog.AskAsync<HostedTestActor, int>(
                actorId,
                static (actor, _) => actor.GetActivatedCountAsync(),
                cancellationToken));

        dispatcher.Release.TrySetResult();
        await activation;

        Assert.Equal(ActorActivationState.Valid, catalog.GetActivationState(actorId));
    }

    [Fact]
    public async Task Creating_entry_is_recoverable_while_directory_acquisition_is_in_flight()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new BlockingAcquireActorDirectory();
        await using var provider = CreateProvider(directory: directory);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var source = provider.GetRequiredService<IActorActivationSnapshotSource>();
        var actorId = ActorId.From("catalog/creating-directory-claim");

        var creation = catalog.CreateAsync<HostedTestActor>(actorId, cancellationToken).AsTask();
        await directory.AcquireEntered.Task.WaitAsync(cancellationToken);

        try
        {
            Assert.Equal(ActorActivationState.Creating, catalog.GetActivationState(actorId));
            var claim = Assert.Single(source.CaptureRecoveryClaims(), record => record.ActorId == actorId);
            Assert.Equal(directory.ProposedActivation, claim.ActivationId);
            await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
                await catalog.AskAsync<HostedTestActor, int>(
                    actorId,
                    static (actor, _) => actor.GetActivatedCountAsync(),
                    cancellationToken));
        }
        finally
        {
            directory.AllowAcquire.TrySetResult();
        }

        await creation;

        Assert.Equal(ActorActivationState.Valid, catalog.GetActivationState(actorId));
    }

    [Fact]
    public async Task CreateAsync_rolls_back_actor_and_route_when_actor_start_hook_fails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStart: true);
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/start-hook-fails");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.False(cache.TryGet(actorId, out _));
        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
    }

    [Fact]
    public async Task CreateAsync_skips_directory_and_cache_for_local_only_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/local-only");

        await hosting.CreateAsync<LocalOnlyHostedTestActor>(actorId, cancellationToken);

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.False(cache.TryGet(actorId, out _));
        Assert.Equal(
            1,
            await runtime.AskAsync<LocalOnlyHostedTestActor, int>(
                actorId,
                static async (actor, _) => await actor.GetActivatedCountAsync(),
                cancellationToken));
    }

    [Fact]
    public async Task CreateAsync_fails_when_same_actor_is_already_active_locally()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/already-active");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await Assert.ThrowsAsync<ActorAlreadyHostedException>(async () =>
            await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken));
    }

    [Fact]
    public async Task CreateAsync_fails_when_directory_route_belongs_to_another_node()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/remote-owned");
        await directory.AcquireAsync(actorId, RemoteReference, ActorActivationId.New(), cancellationToken);

        await Assert.ThrowsAsync<ActorHostedElsewhereException>(async () =>
            await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken));

        var record = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(RemoteNode, record.Node);
        Assert.False(cache.TryGet(actorId, out _));
    }

    [Fact]
    public async Task CreateAsync_fails_when_directory_already_has_a_local_activation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var actorId = ActorId.From("catalog/local-claim-exists");
        var current = await directory.AcquireAsync(
            actorId,
            LocalReference,
            ActorActivationId.New(),
            cancellationToken);

        await Assert.ThrowsAsync<ActorAlreadyHostedException>(async () =>
            await catalog.CreateAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.Equal(
            current.Record.ActivationId,
            (await directory.ResolveAsync(actorId, cancellationToken))!.ActivationId);
        Assert.Equal(ActorActivationState.Invalid, catalog.GetActivationState(actorId));
    }

    [Fact]
    public async Task CreateAsync_reports_unconfirmed_compensation_when_directory_resolve_stalls()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new StallingRollbackDirectory();
        var time = new ManualDeadlineTimeProvider();
        var lifetime = new ActorCompensationLifetime(TimeSpan.FromSeconds(30), time);
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStart: true);
        await using var provider = CreateProvider(
            directory: directory,
            lifecycleDispatcher: dispatcher,
            compensationLifetime: lifetime);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var catalog = provider.GetRequiredService<IActorActivationSnapshotSource>();
        var actorId = ActorId.From("hosting/stalled-rollback");

        var create = hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken).AsTask();
        await Task.WhenAll(directory.RollbackResolveStarted, time.TimerScheduled);
        time.Expire();

        var exception = await Assert.ThrowsAsync<ActorHostingException>(async () => await create);
        Assert.Contains("compensation", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("unconfirmed", exception.Message, StringComparison.OrdinalIgnoreCase);
        var failures = Assert.IsType<AggregateException>(exception.InnerException).InnerExceptions;
        Assert.Contains(failures, failure => failure is ActorCompensationTimeoutException);
        Assert.Contains(catalog.CaptureRecoveryClaims(), record => record.ActorId == actorId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Failed_create_keeps_exact_claim_until_start_finishes_and_destroy_is_retried(
        bool cancelCaller, bool exactRetry)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new UncancellableStartActorLifecycleDispatcher();
        await using var provider = CreateProvider(
            configure: options => options.CallTimeout = TimeSpan.FromSeconds(1),
            lifecycleDispatcher: dispatcher);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var snapshots = provider.GetRequiredService<IActorActivationSnapshotSource>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var actorId = ActorId.From("hosting/unfinished-start");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var creation = catalog.CreateAsync<HostedTestActor>(actorId, caller.Token).AsTask();
        ActorDirectoryRecord claim;

        try
        {
            await dispatcher.Entered.Task.WaitAsync(cancellationToken);
            claim = Assert.Single(snapshots.CaptureRecoveryClaims());
            provider.GetRequiredService<ActorRuntimeOptions>().DeactivationTimeout = TimeSpan.FromMilliseconds(50);
            if (cancelCaller) await caller.CancelAsync();

            var exception = await Assert.ThrowsAsync<ActorHostingException>(() => creation);
            var failures = Assert.IsType<AggregateException>(exception.InnerException).InnerExceptions;
            Assert.Contains(failures, failure => cancelCaller
                ? failure is OperationCanceledException
                : failure is TimeoutException);
            Assert.Contains(failures, failure => failure is ActorHostingStopException);
            Assert.False(dispatcher.Finished.Task.IsCompleted);
            Assert.Equal(ActorActivationState.Deactivating, catalog.GetActivationState(actorId));
            Assert.Equal(claim, Assert.Single(snapshots.CaptureRecoveryClaims()));
            Assert.Equal(claim, await directory.ResolveAsync(actorId, cancellationToken));
            Assert.Equal(0, dispatcher.StopCalls);

            var competing = await directory.AcquireAsync(
                actorId, RemoteReference, ActorActivationId.New(), cancellationToken);
            Assert.False(competing.Acquired);
            Assert.Equal(claim, competing.Record);
            await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
                await catalog.AskAsync<HostedTestActor, int>(actorId,
                    static (actor, _) => actor.GetActivatedCountAsync(), cancellationToken));
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }

        await dispatcher.Finished.Task.WaitAsync(cancellationToken);
        provider.GetRequiredService<ActorRuntimeOptions>().DeactivationTimeout = TimeSpan.FromSeconds(5);
        if (exactRetry)
            await catalog.DestroyExactAsync<HostedTestActor>(
                actorId, claim.OwnerReference, claim.ActivationId, cancellationToken);
        else
            await catalog.DestroyAsync<HostedTestActor>(actorId, cancellationToken);
        Assert.Equal(0, dispatcher.StopCalls);
        Assert.Empty(snapshots.CaptureRecoveryClaims());
        Assert.Equal(ActorActivationState.Invalid, catalog.GetActivationState(actorId));
        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        var replacement = await directory.AcquireAsync(
            actorId, RemoteReference, ActorActivationId.New(), cancellationToken);
        Assert.True(replacement.Acquired);
        await catalog.DestroyExactAsync<HostedTestActor>(
            actorId, claim.OwnerReference, claim.ActivationId, cancellationToken);
        Assert.Equal(replacement.Record, await directory.ResolveAsync(actorId, cancellationToken));
        Assert.Equal(0, dispatcher.StopCalls);
    }

    [Fact]
    public async Task Failed_create_waits_for_start_before_releasing_claim_without_running_stop_hook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new ManualDeadlineTimeProvider();
        var dispatcher = new UncancellableStartActorLifecycleDispatcher();
        await using var provider = CreateProvider(
            lifecycleDispatcher: dispatcher,
            compensationLifetime: new ActorCompensationLifetime(TimeSpan.FromSeconds(30), time));
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var actorId = ActorId.From("hosting/cancelled-start-drains");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var creation = catalog.CreateAsync<HostedTestActor>(actorId, caller.Token).AsTask();

        try
        {
            await dispatcher.Entered.Task.WaitAsync(cancellationToken);
            await caller.CancelAsync();
            await time.TimerScheduled.WaitAsync(cancellationToken);
            Assert.NotNull(await directory.ResolveAsync(actorId, cancellationToken));
            Assert.False(dispatcher.Finished.Task.IsCompleted);
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => creation);
        Assert.True(dispatcher.Finished.Task.IsCompleted);
        Assert.Equal(0, dispatcher.StopCalls);
        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.Empty(provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims());
        Assert.Equal(ActorActivationState.Invalid, catalog.GetActivationState(actorId));
    }

    [Fact]
    public async Task Failed_create_keeps_retired_recovery_claim_when_release_fails_and_can_retry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStart: true);
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var snapshots = provider.GetRequiredService<IActorActivationSnapshotSource>();
        var actorId = ActorId.From("hosting/failed-start-release-retry");

        var exception = await Assert.ThrowsAsync<ActorHostingException>(async () =>
            await catalog.CreateAsync<HostedTestActor>(actorId, cancellationToken));
        var failures = Assert.IsType<AggregateException>(exception.InnerException).InnerExceptions;
        Assert.Contains(failures, failure => failure.Message == "start failed");
        Assert.Contains(failures, failure => failure is ActorDirectoryUnavailableException);
        var claim = Assert.Single(snapshots.CaptureRecoveryClaims());
        Assert.Equal(directory.Record, claim);
        Assert.Equal(ActorActivationState.Deactivating, catalog.GetActivationState(actorId));
        Assert.Equal(0, dispatcher.StopCalls);

        directory.FailRelease = false;
        await catalog.DestroyExactAsync<HostedTestActor>(
            actorId, claim.OwnerReference, claim.ActivationId, cancellationToken);
        Assert.Null(directory.Record);
        Assert.Empty(snapshots.CaptureRecoveryClaims());
        Assert.Equal(ActorActivationState.Invalid, catalog.GetActivationState(actorId));
        Assert.Equal(0, dispatcher.StopCalls);
    }

    [Fact]
    public async Task CreateAsync_does_not_open_admission_when_registered_claim_disappears_before_revalidation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new VanishingActivationDirectory();
        await using var provider = CreateProvider(directory: directory);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("hosting/claim-vanished");

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(async () =>
            await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
        Assert.DoesNotContain(
            provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims(),
            record => record.ActorId == actorId);
    }

    [Fact]
    public async Task EnsureAsync_returns_when_same_type_actor_is_already_active_locally()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("hosting/ensure-existing");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        await hosting.EnsureAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Equal(
            1,
            await runtime.AskAsync<HostedTestActor, int>(
                actorId,
                static async (actor, _) => await actor.GetActivatedCountAsync(),
                cancellationToken));
    }

    [Fact]
    public async Task EnsureAsync_creates_when_actor_is_absent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("hosting/ensure-creates");

        await hosting.EnsureAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Contains(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
    }

    [Fact]
    public async Task EnsureAsync_fails_when_local_actor_type_mismatches()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/type-mismatch");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await Assert.ThrowsAsync<ActorHostingTypeMismatchException>(async () =>
            await hosting.EnsureAsync<OtherHostedTestActor>(actorId, cancellationToken));
    }

    [Fact]
    public async Task EnsureAsync_and_DestroyAsync_require_exact_actor_type_for_existing_local_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/exact-type");

        await hosting.CreateAsync<LocalOnlyHostedTestActor>(actorId, cancellationToken);

        await Assert.ThrowsAsync<ActorHostingTypeMismatchException>(async () =>
            await hosting.EnsureAsync<HostedTestActor>(actorId, cancellationToken));
        await Assert.ThrowsAsync<ActorHostingTypeMismatchException>(async () =>
            await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.False(cache.TryGet(actorId, out _));
    }

    [Fact]
    public async Task EnsureAsync_fails_and_clears_stale_cache_when_directory_owner_is_remote()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/stale-cache");

        await directory.AcquireAsync(actorId, RemoteReference, ActorActivationId.New(), cancellationToken);
        cache.Set(actorId, LocalNode);

        await Assert.ThrowsAsync<ActorHostedElsewhereException>(async () =>
            await hosting.EnsureAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.False(cache.TryGet(actorId, out _));
    }

    [Fact]
    public async Task DestroyAsync_unregisters_local_route_clears_cache_and_stops_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/destroy");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.False(cache.TryGet(actorId, out _));
        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
    }

    [Fact]
    public async Task DestroyAsync_keeps_recovery_evidence_until_exact_release_succeeds()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        await using var provider = CreateProvider(directory: directory);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var catalog = provider.GetRequiredService<IActorActivationSnapshotSource>();
        var actorId = ActorId.From("hosting/release-fails");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(async () =>
            await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken));

        var record = Assert.Single(
            catalog.CaptureRecoveryClaims(),
            record => record.ActorId == actorId);
        Assert.Equal(actorId, record.ActorId);
        Assert.Equal(directory.Record!.ActivationId, record.ActivationId);
    }

    [Fact]
    public async Task Expired_host_drain_keeps_the_retired_claim_until_disposal_without_contacting_the_directory()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        var dispatcher = new RecordingActorLifecycleDispatcher();
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var lifecycle = provider.GetRequiredService<IActorActivationLifecycle>();
        var actor = ActorId.From("shutdown/outage");
        await catalog.CreateAsync<HostedTestActor>(actor, token);
        var identity = provider.GetRequiredService<LocalActorNodeIdentity>();
        Assert.Throws<InvalidOperationException>(() => identity.ExpireSafetyWindow(RemoteReference));
        var reads = directory.ReadCount;
        var claim = directory.Record!;
        identity.ExpireSafetyWindow(LocalReference);
        await lifecycle.DrainAsync(token);
        await lifecycle.DrainAsync(token);
        Assert.Equal(reads, directory.ReadCount);
        Assert.Equal(0, directory.ReleaseCount);
        Assert.Single(dispatcher.Events, entry => entry.Kind == "stop");
        Assert.Equal(claim, Assert.Single(provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims()));
        Assert.False(provider.GetRequiredService<IActorDirectoryCache>().TryGet(actor, out _));
        await provider.DisposeAsync();
        Assert.Equal(0, directory.ReleaseCount);
        Assert.Single(dispatcher.Events, entry => entry.Kind == "stop");
    }

    [Fact]
    public async Task Explicit_destroy_reports_an_unconfirmed_claim_without_contacting_the_directory_after_expiry()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        await using var provider = CreateProvider(directory: directory);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actor = ActorId.From("shutdown/explicit");
        await catalog.CreateAsync<HostedTestActor>(actor, token);
        provider.GetRequiredService<LocalActorNodeIdentity>().ExpireSafetyWindow(LocalReference);
        await Assert.ThrowsAsync<ActorDirectoryUnavailableException>(async () =>
            await catalog.DestroyAsync<HostedTestActor>(actor, token));
        Assert.Equal(0, directory.ReleaseCount);
        Assert.Single(provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims());
    }

    [Fact]
    public async Task Superseded_incarnation_only_retires_its_own_cell_even_if_stop_hook_fails()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        await using var provider = CreateProvider(directory: directory,
            lifecycleDispatcher: new ThrowingActorLifecycleDispatcher(throwOnStop: true));
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actor = ActorId.From("shutdown/superseded");
        await catalog.CreateAsync<HostedTestActor>(actor, token);
        var identity = provider.GetRequiredService<LocalActorNodeIdentity>();
        Assert.Throws<InvalidOperationException>(() => identity.ConfirmSuperseded(RemoteReference));
        var reads = directory.ReadCount;
        var claim = directory.Record;
        identity.ExpireSafetyWindow(LocalReference);
        identity.ConfirmSuperseded(LocalReference);
        await provider.GetRequiredService<IActorActivationLifecycle>().DrainAsync(token);
        Assert.Equal(reads, directory.ReadCount);
        Assert.Equal(0, directory.ReleaseCount);
        Assert.Same(claim, directory.Record);
        Assert.Empty(provider.GetRequiredService<IActorActivationSnapshotSource>().CaptureRecoveryClaims());
        Assert.Equal(ActorState.Dead, provider.GetRequiredService<IActorRuntime>().GetState(actor));
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("false")]
    [InlineData("unconfirmed")]
    [InlineData("storage")]
    [InlineData("expired-false")]
    [InlineData("expired-socket")]
    public async Task Replacement_during_release_never_masks_ambiguous_fencing_or_storage_failure(string outcome)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = new FailingReleaseActivationDirectory();
        await using var provider = CreateProvider(directory: directory);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actor = ActorId.From("shutdown/race");
        await catalog.CreateAsync<HostedTestActor>(actor, token);
        var identity = provider.GetRequiredService<LocalActorNodeIdentity>();
        var reads = directory.ReadCount;
        directory.OnRelease = () =>
        {
            if (outcome.StartsWith("expired-", StringComparison.Ordinal)) identity.ExpireSafetyWindow(LocalReference);
            else if (outcome != "unconfirmed") identity.ConfirmSuperseded(LocalReference);
            if (outcome is "false" or "expired-false") return false;
            if (outcome == "expired-socket") throw new System.Net.Sockets.SocketException();
            if (outcome == "storage") throw new IOException("Storage failed");
            throw new ClusterMembershipFencedException("Lost membership")
            {
                SupersededReference = outcome == "replaced" ? LocalReference : null
            };
        };
        var lifecycle = provider.GetRequiredService<IActorActivationLifecycle>();
        var snapshots = provider.GetRequiredService<IActorActivationSnapshotSource>();
        if (outcome is "storage" or "unconfirmed" or "expired-socket")
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(async () => await lifecycle.DrainAsync(token));
            var cause = Assert.Single(failure.InnerExceptions);
            if (outcome == "storage") Assert.IsType<IOException>(cause);
            else if (outcome == "expired-socket") Assert.IsType<System.Net.Sockets.SocketException>(cause);
            else Assert.IsType<ClusterMembershipFencedException>(cause);
            Assert.Single(snapshots.CaptureRecoveryClaims());
        }
        else
        {
            await lifecycle.DrainAsync(token);
            if (outcome == "expired-false") Assert.Single(snapshots.CaptureRecoveryClaims());
            else Assert.Empty(snapshots.CaptureRecoveryClaims());
        }
        Assert.Equal(reads, directory.ReadCount);
        Assert.Equal(1, directory.ReleaseCount);
    }

    [Fact]
    public async Task DestroyAsync_retires_local_cell_without_releasing_a_new_claim_on_the_same_node()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = new TestActorDirectory();
        var dispatcher = new RecordingActorLifecycleDispatcher();
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var actor = ActorId.From("shutdown/same-node-replacement");
        await catalog.CreateAsync<HostedTestActor>(actor, token);
        var original = (await directory.ResolveAsync(actor, token))!;
        await directory.ReleaseClaimAsync(actor, original.OwnerReference, original.ActivationId, token);
        var replacement = ActorActivationId.New();
        await directory.AcquireAsync(actor, original.OwnerReference, replacement, token);

        // A delayed exact retirement still belongs to the old local cell.
        await catalog.DestroyExactAsync<HostedTestActor>(actor, original.OwnerReference, original.ActivationId, token);

        Assert.Equal(replacement, (await directory.ResolveAsync(actor, token))!.ActivationId);
        Assert.Equal(ActorState.Dead, provider.GetRequiredService<IActorRuntime>().GetState(actor));
        Assert.Single(dispatcher.Events, entry => entry.Kind == "stop");
    }

    [Fact]
    public async Task DestroyExactAsync_does_not_destroy_a_replacement_activation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var readableDirectory = provider.GetRequiredService<IActorDirectory>();
        var directory = readableDirectory;
        var actorId = ActorId.From("hosting/stale-destroy");
        var owner = LocalReference;
        var currentActivation = new ActorActivationId(Guid.Parse("83000000-0000-0000-0000-000000000000"));
        var acquired = await directory.AcquireAsync(actorId, owner, currentActivation, cancellationToken);
        await hosting.ActivateExactAsync(
            typeof(HostedTestActor),
            new ActorLifecycleTarget(actorId, owner, currentActivation),
            ActorPlacementCreateMode.Ensure,
            cancellationToken);

        await hosting.DestroyExactAsync<HostedTestActor>(
            actorId,
            owner,
            new ActorActivationId(Guid.Parse("84000000-0000-0000-0000-000000000000")),
            cancellationToken);

        Assert.Equal(ActorState.Active, runtime.GetState(actorId));
        Assert.Equal(currentActivation, (await readableDirectory.ResolveAsync(actorId, cancellationToken))!.ActivationId);

        await hosting.DestroyExactAsync<HostedTestActor>(
            actorId,
            new NodeReference(
                owner.Cluster,
                owner.Node,
                new NodeIncarnationId(Guid.Parse("85000000-0000-0000-0000-000000000000"))),
            currentActivation,
            cancellationToken);

        Assert.Equal(ActorState.Active, runtime.GetState(actorId));

        await hosting.DestroyExactAsync<HostedTestActor>(
            actorId,
            owner,
            currentActivation,
            cancellationToken);
    }

    [Fact]
    public async Task Exact_call_does_not_dispatch_to_a_replacement_activation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var catalog = provider.GetRequiredService<ActorActivationCatalog>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var actorId = ActorId.From("hosting/stale-call");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        var first = Assert.IsType<ActorDirectoryRecord>(
            await directory.ResolveAsync(actorId, cancellationToken));

        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);
        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        var replacement = Assert.IsType<ActorDirectoryRecord>(
            await directory.ResolveAsync(actorId, cancellationToken));
        Assert.NotEqual(first.ActivationId, replacement.ActivationId);

        var exception = await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
            await ((IActorActivationDispatcher)catalog).AskExactAsync(
                typeof(HostedTestActor),
                actorId,
                first.ActivationId,
                static async (actor, _) => await ((HostedTestActor)actor).GetActivatedCountAsync(),
                cancellationToken));

        Assert.True(exception.DefinitelyNotExecuted);
    }

    [Fact]
    public async Task DestroyAsync_runs_actor_stop_hook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new RecordingActorLifecycleDispatcher();
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/stop-hook");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Equal(
            [
                ("start", actorId.Value, typeof(HostedTestActor)),
                ("stop", actorId.Value, typeof(HostedTestActor))
            ],
            dispatcher.Events);
    }

    [Fact]
    public async Task ActorHosting_uses_hotfix_actor_lifecycle_dispatcher_when_hotfix_runtime_is_loaded()
    {
        HotfixLifecycleHostedFixture.Events.Clear();
        var cancellationToken = TestContext.Current.CancellationToken;
        var scan = HotfixBehaviorScanner.Scan(
            typeof(HotfixLifecycleHostedFixture.RoomBehavior).Assembly,
            [typeof(HotfixLifecycleHostedFixture.RoomBehavior)]);
        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        await using var table = new HotfixDispatchTable(
            1,
            scan.Methods,
            scan.Services,
            scan.ActorMethods,
            scan.ActorLifecycles);
        await using var hotfixServices = new ServiceCollection()
            .AddSingleton(new HotfixLifecycleHostedFixture.Marker("hotfix"))
            .BuildServiceProvider();
        table.ValidateModuleActivation(hotfixServices);
        var snapshot = new HotfixRuntimeSnapshot(
            new HotfixServiceInvoker(table),
            hotfixServices,
            table,
            hotfixServices,
            typeof(HotfixLifecycleHostedFixture.RoomBehavior).Assembly,
            loadContext: null,
            sourceVersion: "test",
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired: null);
        var rootServices = new ServiceCollection()
            .AddSingleton<IHotfixRuntimeAccessor>(new FixedHotfixRuntimeAccessor(snapshot))
            .AddSingleton<HotfixActorLifecycleInvoker>()
            .BuildServiceProvider();
        var dispatcher = new HotfixActorLifecycleDispatcher(rootServices);
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/hotfix-lifecycle");

        await hosting.CreateAsync<HotfixLifecycleHostedFixture.RoomActor>(actorId, cancellationToken);
        var actor = await hosting.AskAsync<HotfixLifecycleHostedFixture.RoomActor, HotfixLifecycleHostedFixture.RoomActor>(
            actorId,
            static (self, _) => new ValueTask<HotfixLifecycleHostedFixture.RoomActor>(self),
            cancellationToken);
        var record = await provider.GetRequiredService<IActorDirectory>().ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.NotEqual(default, actor.Context.ActivationId);
        Assert.Equal(record.ActivationId, actor.Context.ActivationId);
        Assert.Equal(record.ActivationId, actor.StartedActivationId);
        await hosting.DestroyAsync<HotfixLifecycleHostedFixture.RoomActor>(actorId, cancellationToken);
        Assert.Equal(record.ActivationId, actor.StoppedActivationId);

        Assert.Equal(["start:hosting/hotfix-lifecycle:hotfix", "stop:hosting/hotfix-lifecycle:hotfix"], HotfixLifecycleHostedFixture.Events);
    }

    [Fact]
    public async Task ActorHosting_allows_hotfix_actor_start_hook_to_create_timer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var timerBackend = new LifecycleTimerBackend();
        var scan = HotfixBehaviorScanner.Scan(
            typeof(HotfixLifecycleTimerFixture.RoomBehavior).Assembly,
            [typeof(HotfixLifecycleTimerFixture.RoomBehavior)]);
        Assert.True(scan.Succeeded, string.Join(Environment.NewLine, scan.Diagnostics));
        await using var table = new HotfixDispatchTable(
            1,
            scan.Methods,
            scan.Services,
            scan.ActorMethods,
            scan.ActorLifecycles);
        await using var hotfixServices = new ServiceCollection()
            .AddSingleton<ILakonaTimerBackend>(timerBackend)
            .BuildServiceProvider();
        table.ValidateModuleActivation(hotfixServices);
        var snapshot = new HotfixRuntimeSnapshot(
            new HotfixServiceInvoker(table),
            hotfixServices,
            table,
            hotfixServices,
            typeof(HotfixLifecycleTimerFixture.RoomBehavior).Assembly,
            loadContext: null,
            sourceVersion: "test",
            sourcePath: null,
            ownsRuntimeResources: false,
            onRetired: null);
        var rootServices = new ServiceCollection()
            .AddSingleton<IHotfixRuntimeAccessor>(new FixedHotfixRuntimeAccessor(snapshot))
            .AddSingleton<HotfixActorLifecycleInvoker>()
            .BuildServiceProvider();
        var dispatcher = new HotfixActorLifecycleDispatcher(rootServices);
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);

        await provider.GetRequiredService<ActorActivationCatalog>()
            .CreateAsync<HotfixLifecycleTimerFixture.RoomActor>(ActorId.From("hosting/hotfix-lifecycle-timer"), cancellationToken);

        Assert.Equal(1, timerBackend.PeriodicTimerCount);
    }

    [Fact]
    public async Task DestroyAsync_logs_actor_stop_hook_failure_and_completes_cleanup()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStop: true);
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/stop-hook-fails");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.False(cache.TryGet(actorId, out _));
        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
        Assert.Equal(ActorState.Dead, runtime.GetState(actorId));
    }

    [Fact]
    public async Task DestroyAsync_is_idempotent_when_actor_and_route_are_absent()
    {
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();

        await hosting.DestroyAsync<HostedTestActor>(
            ActorId.From("hosting/missing"),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DestroyAsync_preserves_remote_route_but_removes_stale_local_cache_and_cell()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/remote-preserved");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        var localRecord = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(localRecord);
        await directory.ReleaseClaimAsync(actorId, localRecord.OwnerReference, localRecord.ActivationId, cancellationToken);
        await directory.AcquireAsync(actorId, RemoteReference, localRecord.ActivationId, cancellationToken);
        cache.Set(actorId, LocalNode);

        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        var record = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(RemoteNode, record.Node);
        Assert.False(cache.TryGet(actorId, out _));
        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
    }

    [Fact]
    public async Task DestroyAsync_does_not_restore_local_route_when_stop_hook_times_out_but_kernel_stop_drains()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new BlockingStopActorLifecycleDispatcher();
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var options = provider.GetRequiredService<ActorRuntimeOptions>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/stop-timeout");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        options.DeactivationTimeout = TimeSpan.FromMilliseconds(20);
        await Assert.ThrowsAsync<ActorHostingStopException>(async () =>
            await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken));

        Assert.NotNull(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.Equal(ActorState.Draining, runtime.GetState(actorId));
        dispatcher.Release.TrySetResult();
        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);
    }

    [Fact]
    public async Task DestroyAsync_does_not_restore_local_cache_when_remote_owner_appears_after_stop_timeout()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new RemoteOwnerAfterLocalUnregisterDirectory();
        var dispatcher = new BlockingStopActorLifecycleDispatcher();
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var options = provider.GetRequiredService<ActorRuntimeOptions>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/timeout-remote-steals");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);
        options.DeactivationTimeout = TimeSpan.FromMilliseconds(20);
        await Assert.ThrowsAsync<ActorHostingStopException>(async () =>
            await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken));

        var record = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(LocalNode, record.Node);
        Assert.Equal(ActorState.Draining, runtime.GetState(actorId));
        dispatcher.Release.TrySetResult();
        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);
    }

    [Fact]
    public async Task DestroyAsync_logs_actor_stop_failure_and_completes_cleanup()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStop: true);
        await using var provider = CreateProvider(lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var directory = provider.GetRequiredService<IActorDirectory>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/deactivate-throws");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        Assert.Null(await directory.ResolveAsync(actorId, cancellationToken));
        Assert.DoesNotContain(actorId, runtime.GetActiveActorIds(typeof(HostedTestActor)));
        Assert.Equal(ActorState.Dead, runtime.GetState(actorId));
    }

    [Fact]
    public async Task DestroyAsync_releases_only_its_exact_claim_when_stop_hook_throws()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new RemoteOwnerAfterLocalUnregisterDirectory();
        var dispatcher = new ThrowingActorLifecycleDispatcher(throwOnStop: true);
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var cache = provider.GetRequiredService<IActorDirectoryCache>();
        var actorId = ActorId.From("hosting/throw-remote-steals");

        await hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken);

        await hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken);

        var record = await directory.ResolveAsync(actorId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(RemoteNode, record.Node);
    }

    [Fact]
    public async Task CreateEnsureDestroy_for_same_actor_id_are_serialized()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new DelayingActorDirectory();
        await using var provider = CreateProvider(directory: directory);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var actorId = ActorId.From("hosting/serialized");

        var create = hosting.CreateAsync<HostedTestActor>(actorId, cancellationToken).AsTask();
        var destroy = hosting.DestroyAsync<HostedTestActor>(actorId, cancellationToken).AsTask();

        await Task.WhenAll(create, destroy);

        Assert.Equal(1, directory.MaxConcurrentOperations);
    }

    [Fact]
    public async Task Graceful_lifecycle_drain_retires_every_activation_and_releases_its_exact_routes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = new TestActorDirectory();
        var dispatcher = new RecordingActorLifecycleDispatcher();
        await using var provider = CreateProvider(directory: directory, lifecycleDispatcher: dispatcher);
        var placement = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var lifecycle = provider.GetRequiredService<IActorActivationLifecycle>();
        var first = ActorId.From("shutdown/first");
        var second = ActorId.From("shutdown/second");

        await placement.CreateAsync<HostedTestActor>(first, cancellationToken);
        await placement.CreateAsync<HostedTestActor>(second, cancellationToken);

        await lifecycle.DrainAsync(cancellationToken);

        Assert.Equal(ActorState.Dead, runtime.GetState(first));
        Assert.Equal(ActorState.Dead, runtime.GetState(second));
        Assert.Null(await directory.ResolveAsync(first, cancellationToken));
        Assert.Null(await directory.ResolveAsync(second, cancellationToken));
        Assert.Equal(
            [first.Value, second.Value],
            dispatcher.Events
                .Where(static entry => entry.Kind == "stop")
                .Select(static entry => entry.ActorId)
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Graceful_lifecycle_drain_rejects_new_activations()
    {
        await using var provider = CreateProvider();
        var placement = provider.GetRequiredService<ActorActivationCatalog>();
        var lifecycle = provider.GetRequiredService<IActorActivationLifecycle>();

        await lifecycle.DrainAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await placement.CreateAsync<HostedTestActor>(
                ActorId.From("shutdown/late"),
                TestContext.Current.CancellationToken));
        Assert.Contains("draining", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static ServiceProvider CreateProvider(
        Action<ActorRuntimeOptions>? configure = null,
        IActorDirectory? directory = null,
        IActorLifecycleDispatcher? lifecycleDispatcher = null,
        ActorCompensationLifetime? compensationLifetime = null)
    {
        directory ??= new TestActorDirectory();
        var identity = new LocalActorNodeIdentity(LocalNode);
        identity.Observe(LocalReference);
        var services = new ServiceCollection()
            .AddSingleton(identity);
        if (compensationLifetime is not null)
            services.AddSingleton(compensationLifetime);

        services
            .AddLakonaGameServerActors(configure)
            .AddSingleton(directory)
            .AddSingleton<IActorDirectoryCache, InMemoryActorDirectoryCache>();

        if (lifecycleDispatcher is not null)
        {
            services.AddSingleton(lifecycleDispatcher);
        }

        return services.BuildServiceProvider();
    }

    private class HostedTestActor : GameActor
    {
        public async ValueTask<int> GetActivatedCountAsync()
        {
            await Task.Yield();
            return 1;
        }
    }

    private sealed class OtherHostedTestActor : GameActor;

    [ActorLocalOnly]
    private sealed class LocalOnlyHostedTestActor : HostedTestActor;

    private sealed class RecordingActorLifecycleDispatcher : IActorLifecycleDispatcher
    {
        public List<(string Kind, string ActorId, Type ActorType)> Events { get; } = [];

        public bool HasStartHook(Type actorType)
        {
            return true;
        }

        public bool HasStopHook(Type actorType)
        {
            return true;
        }

        public ValueTask StartAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken)
        {
            Assert.IsType(actorType, actor);
            Events.Add(("start", actorId.Value, actorType));
            return default;
        }

        public ValueTask StopAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken)
        {
            Assert.IsType(actorType, actor);
            Events.Add(("stop", actorId.Value, actorType));
            return default;
        }
    }

    private sealed class BlockingStartActorLifecycleDispatcher : IActorLifecycleDispatcher
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasStartHook(Type actorType) => true;

        public bool HasStopHook(Type actorType) => false;

        public async ValueTask StartAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public ValueTask StopAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken = default) => default;
    }

    private sealed class UncancellableStartActorLifecycleDispatcher : IActorLifecycleDispatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls { get; private set; }

        public bool HasStartHook(Type actorType) => true;
        public bool HasStopHook(Type actorType) => true;

        public async ValueTask StartAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task;
            Finished.TrySetResult();
        }

        public ValueTask StopAsync(Type actorType, ActorId actorId, object actor, CancellationToken cancellationToken)
        {
            StopCalls++;
            return default;
        }
    }

    private sealed class BlockingStopActorLifecycleDispatcher : IActorLifecycleDispatcher
    {
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HasStartHook(Type actorType) => false;

        public bool HasStopHook(Type actorType) => true;

        public ValueTask StartAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken = default) => default;

        public async ValueTask StopAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken = default)
        {
            await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class ThrowingActorLifecycleDispatcher(
        bool throwOnStart = false,
        bool throwOnStop = false) : IActorLifecycleDispatcher
    {
        public int StopCalls { get; private set; }

        public bool HasStartHook(Type actorType)
        {
            return true;
        }

        public bool HasStopHook(Type actorType)
        {
            return true;
        }

        public ValueTask StartAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken)
        {
            if (throwOnStart)
            {
                throw new InvalidOperationException("start failed");
            }

            return default;
        }

        public ValueTask StopAsync(
            Type actorType,
            ActorId actorId,
            object actor,
            CancellationToken cancellationToken)
        {
            StopCalls++;
            if (throwOnStop)
            {
                throw new InvalidOperationException("stop failed");
            }

            return default;
        }
    }

    public static class HotfixLifecycleHostedFixture
    {
        public static List<string> Events { get; } = [];

        public sealed class RoomActor : GameActor
        {
            public ActorActivationId StartedActivationId;
            public ActorActivationId StoppedActivationId;
        }

        public sealed record Marker(string Value);

        [Lakona.Game.Server.Hotfix.Abstractions.HotfixBehaviorOf(typeof(RoomActor))]
        public sealed class RoomBehavior
        {
            [Lakona.Game.Server.Hotfix.Abstractions.ActorStart]
            public ValueTask StartAsync(RoomActor self, Lakona.Game.Server.Hotfix.Abstractions.ActorStartCall call)
            {
                self.StartedActivationId = self.Context.ActivationId;
                var marker = call.Services.GetRequiredService<Marker>();
                Events.Add($"start:{call.ActorId}:{marker.Value}");
                return default;
            }

            [Lakona.Game.Server.Hotfix.Abstractions.ActorStop]
            public ValueTask StopAsync(RoomActor self, Lakona.Game.Server.Hotfix.Abstractions.ActorStopCall call)
            {
                self.StoppedActivationId = self.Context.ActivationId;
                var marker = call.Services.GetRequiredService<Marker>();
                Events.Add($"stop:{call.ActorId}:{marker.Value}");
                return default;
            }
        }
    }

    public static class HotfixLifecycleTimerFixture
    {
        public sealed class RoomActor : GameActor;

        public sealed class TimerArgs;

        public sealed class TimerCallback;

        public static TestTimerEntry<TimerArgs> TimerEntry { get; } = new(
            typeof(TimerCallback).FullName!,
            "TickAsync",
            42UL);

        [Lakona.Game.Server.Hotfix.Abstractions.HotfixBehaviorOf(typeof(RoomActor))]
        public sealed class RoomBehavior
        {
            [Lakona.Game.Server.Hotfix.Abstractions.ActorStart]
            public async ValueTask StartAsync(RoomActor self, Lakona.Game.Server.Hotfix.Abstractions.ActorStartCall call)
            {
                _ = self;
                await global::Lakona.Game.Server.TestingSupport.TestTimer.CreatePeriodicTimerAsync(
                    TimerEntry,
                    TimeSpan.Zero,
                    TimeSpan.FromSeconds(1),
                    new TimerArgs(),
                    call.CancellationToken);
            }
        }
    }

    private sealed class LifecycleTimerBackend : ILakonaTimerBackend
    {
        public int PeriodicTimerCount { get; private set; }

        public TimerId CreateTimer<TActor, TBehavior, TArgs>(
            TActor actor, Func<TBehavior, ActorTimerCallback<TActor, TArgs>> selector,
            TimeSpan dueTime, TimeSpan? period, TArgs args)
            where TActor : global::Lakona.Game.Server.Actors.Actor where TBehavior : class
        {
            PeriodicTimerCount++;
            return TimerId.FromGuid(Guid.NewGuid());
        }

        public void DestroyTimer(global::Lakona.Game.Server.Actors.Actor actor, TimerId timerId) { }
    }

    private sealed class FixedHotfixRuntimeAccessor(HotfixRuntimeSnapshot snapshot) : IHotfixRuntimeAccessor
    {
        public HotfixRuntimeSnapshot Current => snapshot;
    }

    private sealed class DelayingActorDirectory : IActorDirectory
    {
        private readonly TestActorDirectory _inner = new();
        private int _currentOperations;

        public int MaxConcurrentOperations { get; private set; }

        public async ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default)
        {
            using var _ = await EnterAsync(cancellationToken);
            return await _inner.ResolveAsync(actorId, cancellationToken);
        }

        public async ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            using var _ = await EnterAsync(cancellationToken);
            return await _inner.AcquireAsync(actorId, proposedOwner, proposedActivation, cancellationToken);
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default)
        {
            using var _ = await EnterAsync(cancellationToken);
            return await _inner.ReleaseClaimAsync(actorId, expectedOwner, expectedActivation, cancellationToken);
        }

        private async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref _currentOperations);
            MaxConcurrentOperations = Math.Max(MaxConcurrentOperations, current);
            await Task.Delay(25, cancellationToken);
            return new Releaser(this);
        }

        private sealed class Releaser(DelayingActorDirectory directory) : IDisposable
        {
            public void Dispose()
            {
                Interlocked.Decrement(ref directory._currentOperations);
            }
        }
    }

    private sealed class BlockingAcquireActorDirectory : IActorDirectory
    {
        private readonly TestActorDirectory inner = new();

        public TaskCompletionSource AcquireEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowAcquire { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ActorActivationId ProposedActivation { get; private set; }

        public ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default) =>
            inner.ResolveAsync(actorId, cancellationToken);

        public async ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            ProposedActivation = proposedActivation;
            AcquireEntered.TrySetResult();
            await AllowAcquire.Task.WaitAsync(cancellationToken);
            return await inner.AcquireAsync(
                actorId,
                proposedOwner,
                proposedActivation,
                cancellationToken);
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) =>
            inner.ReleaseClaimAsync(actorId, expectedOwner, expectedActivation, cancellationToken);
    }

    private sealed class RemoteOwnerAfterLocalUnregisterDirectory : IActorDirectory
    {
        private readonly TestActorDirectory _inner = new();

        public ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default)
        {
            return _inner.ResolveAsync(actorId, cancellationToken);
        }

        public ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            return _inner.AcquireAsync(actorId, proposedOwner, proposedActivation, cancellationToken);
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default)
        {
            var released = await _inner.ReleaseClaimAsync(actorId, expectedOwner, expectedActivation, cancellationToken).ConfigureAwait(false);
            if (released)
            {
                await _inner.AcquireAsync(
                    actorId,
                    RemoteReference,
                    ActorActivationId.New(),
                    cancellationToken).ConfigureAwait(false);
            }

            return released;
        }
    }

    private sealed class VanishingActivationDirectory : IActorDirectory
    {
        private ActorDirectoryRecord? record;
        private int resolveCalls;

        public ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default) =>
            new(resolveCalls++ == 0 ? record : null);

        public ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            record ??= new ActorDirectoryRecord(actorId, proposedOwner, proposedActivation, DateTimeOffset.UtcNow);
            return new ValueTask<ActorActivationAcquireResult>(new ActorActivationAcquireResult(record, true));
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => new(false);
    }

    private sealed class StallingRollbackDirectory : IActorDirectory
    {
        private readonly TaskCompletionSource<ActorDirectoryRecord?> stalledResolve =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ActorDirectoryRecord? record;
        private int resolveCalls;

        public TaskCompletionSource RollbackResolveStartedSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RollbackResolveStarted => RollbackResolveStartedSource.Task;

        public ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref resolveCalls) <= 2)
                return new ValueTask<ActorDirectoryRecord?>(record);

            RollbackResolveStartedSource.TrySetResult();
            return new ValueTask<ActorDirectoryRecord?>(stalledResolve.Task);
        }

        public ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            record ??= new ActorDirectoryRecord(actorId, proposedOwner, proposedActivation, DateTimeOffset.UtcNow);
            return new ValueTask<ActorActivationAcquireResult>(new ActorActivationAcquireResult(record, true));
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => new(false);
    }

    private sealed class FailingReleaseActivationDirectory : IActorDirectory
    {
        public ActorDirectoryRecord? Record { get; private set; }
        public bool FailRelease { get; set; } = true;
        public Func<bool>? OnRelease { get; set; }
        public int ReadCount { get; private set; }
        public int ReleaseCount { get; private set; }

        public ValueTask<ActorDirectoryRecord?> ResolveAsync(
            ActorId actorId,
            CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return new(Record);
        }

        public ValueTask<ActorActivationAcquireResult> AcquireAsync(
            ActorId actorId,
            NodeReference proposedOwner,
            ActorActivationId proposedActivation,
            CancellationToken cancellationToken = default)
        {
            Record ??= new ActorDirectoryRecord(actorId, proposedOwner, proposedActivation, DateTimeOffset.UtcNow);
            return new ValueTask<ActorActivationAcquireResult>(new ActorActivationAcquireResult(Record, true));
        }

        public ValueTask<bool> ReleaseAsync(ActorId actorId, ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> ReleaseClaimAsync(
            ActorId actorId,
            NodeReference expectedOwner,
            ActorActivationId expectedActivation,
            CancellationToken cancellationToken = default)
        {
            ReleaseCount++;
            if (OnRelease is not null) return new(OnRelease());
            if (FailRelease)
                throw new ActorDirectoryUnavailableException("Injected release failure.");
            if (Record?.ActorId != actorId || Record.OwnerReference != expectedOwner || Record.ActivationId != expectedActivation)
                return new(false);
            Record = null;
            return new(true);
        }
    }

}
