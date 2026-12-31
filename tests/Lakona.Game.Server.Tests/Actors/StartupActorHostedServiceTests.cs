using Lakona.Game.Cluster;
using Lakona.Game.Server;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Lakona.Game.Server.Hotfix.Loading;
using Lakona.Game.Server.Hotfix.Timers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lakona.Game.Server.Tests.Actors;

public sealed class StartupActorHostedServiceTests
{
    [Fact]
    public async Task StartAsync_creates_one_capable_replica_before_publishing_descriptor()
    {
        var provider = CreateProvider(["matchmaking"]);
        await using (provider)
        {
            var hosted = provider.GetRequiredService<StartupActorHostedService>();

            await hosted.StartAsync(TestContext.Current.CancellationToken);

            var runtime = provider.GetRequiredService<IActorRuntime>();
            var actorId = Assert.Single(runtime.GetActiveActorIds(typeof(MatchmakingActor)));
            Assert.Equal("matchmaking/@startup/node-a", actorId.Value);
            var descriptor = Assert.Single(provider.GetRequiredService<StartupActorDescriptorCatalog>().Snapshot());
            Assert.Equal("matchmaking", descriptor.Actor);
            Assert.Equal("build-1", descriptor.HotfixVersion);
        }
    }

    [Fact]
    public async Task StartAsync_skips_replica_when_node_is_not_capable()
    {
        var provider = CreateProvider([]);
        await using (provider)
        {
            var hosted = provider.GetRequiredService<StartupActorHostedService>();

            await hosted.StartAsync(TestContext.Current.CancellationToken);

            Assert.Empty(provider.GetRequiredService<IActorRuntime>().GetActiveActorIds(typeof(MatchmakingActor)));
            Assert.Empty(provider.GetRequiredService<StartupActorDescriptorCatalog>().Snapshot());
        }
    }

    [Fact]
    public async Task StartAsync_publishes_startup_actor_descriptors_after_creation()
    {
        var refresher = new RecordingRefresher();
        var provider = CreateProvider(["matchmaking"], refresher);
        await using (provider)
        {
            refresher.Catalog = provider.GetRequiredService<StartupActorDescriptorCatalog>();

            await provider.GetRequiredService<StartupActorHostedService>()
                .StartAsync(TestContext.Current.CancellationToken);

            Assert.Equal("matchmaking", Assert.Single(Assert.Single(refresher.Published)).Actor);
        }
    }

    [Fact]
    public async Task StopAsync_does_not_republish_descriptors_after_membership_is_stopping()
    {
        var refresher = new RecordingRefresher();
        var provider = CreateProvider(["matchmaking"], refresher);
        await using (provider)
        {
            refresher.Catalog = provider.GetRequiredService<StartupActorDescriptorCatalog>();
            var hosted = provider.GetRequiredService<StartupActorHostedService>();
            await hosted.StartAsync(TestContext.Current.CancellationToken);

            await hosted.StopAsync(TestContext.Current.CancellationToken);

            Assert.Single(refresher.Published);
            Assert.Empty(provider.GetRequiredService<StartupActorDescriptorCatalog>().Snapshot());
            Assert.Empty(provider.GetRequiredService<IActorRuntime>().GetActiveActorIds(typeof(MatchmakingActor)));
        }
    }

    [Fact]
    public async Task PrepareAsync_keeps_startup_replica_available_across_hotfix_version_change()
    {
        var refresher = new RecordingRefresher();
        var provider = CreateProvider(["matchmaking"], refresher);
        await using (provider)
        {
            refresher.Catalog = provider.GetRequiredService<StartupActorDescriptorCatalog>();
            var hosted = provider.GetRequiredService<StartupActorHostedService>();
            await hosted.StartAsync(TestContext.Current.CancellationToken);
            var candidate = Snapshot("build-2");

            await using var transaction = await hosted.PrepareAsync(
                provider.GetRequiredService<IHotfixRuntimeAccessor>().Current,
                candidate,
                TestContext.Current.CancellationToken);

            Assert.Equal("build-1", Assert.Single(refresher.Published.Last()).HotfixVersion);
            Assert.Single(provider.GetRequiredService<IActorRuntime>().GetActiveActorIds(typeof(MatchmakingActor)));
            await transaction.ActivateAsync(TestContext.Current.CancellationToken);
            Assert.Equal("build-2", Assert.Single(refresher.Published.Last()).HotfixVersion);
            Assert.Single(provider.GetRequiredService<IActorRuntime>().GetActiveActorIds(typeof(MatchmakingActor)));
        }
    }

    [Fact]
    public async Task Rollback_refresh_failure_marks_node_unavailable_and_is_reported()
    {
        var refresher = new RecordingRefresher { FailOnRefresh = 4 };
        var provider = CreateProvider(["matchmaking"], refresher);
        await using (provider)
        {
            refresher.Catalog = provider.GetRequiredService<StartupActorDescriptorCatalog>();
            var hosted = provider.GetRequiredService<StartupActorHostedService>();
            await hosted.StartAsync(TestContext.Current.CancellationToken);
            await using var transaction = await hosted.PrepareAsync(
                provider.GetRequiredService<IHotfixRuntimeAccessor>().Current,
                Snapshot("build-2"),
                TestContext.Current.CancellationToken);
            await transaction.ActivateAsync(TestContext.Current.CancellationToken);

            var failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                await transaction.RollbackAsync(TestContext.Current.CancellationToken));
            Assert.Contains("closed locally", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Stopping=Confirmed", failure.Message, StringComparison.Ordinal);

            Assert.True(refresher.WasMarkedUnavailable);
            Assert.Empty(provider.GetRequiredService<StartupActorDescriptorCatalog>().Snapshot());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_candidate_cannot_strand_the_started_publication_gate(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider(["matchmaking"]);
        var hosted = provider.GetRequiredService<StartupActorHostedService>();
        await hosted.StartAsync(token);
        var failing = new RejectingParticipant(cancel);
        await using var manager = new HotfixManager(
            new CurrentDirectoryHotfixAssemblySource(Path.GetTempPath(), "unused.dll"),
            participants: [new StartupActorPublicationParticipant(hosted), failing]);
        var services = new CandidateServices();
        var table = new HotfixDispatchTable(2, []);
        var candidate = new HotfixRuntimeSnapshot(new HotfixServiceInvoker(table), services,
            table, services, null, null, "build-2", null, true, null);
        var publication = manager.PublishCandidateAsync(candidate,
            new HotfixSnapshot("build-2", null, DateTimeOffset.UtcNow, 2, [], null, null, null), token).AsTask();

        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
        else
        {
            var result = await publication;
            Assert.False(result.Succeeded);
            Assert.Contains("activation failed", result.Diagnostics);
            Assert.Contains("rollback failed", result.Diagnostics);
        }
        Assert.True(failing.RolledBackOnCandidate);
        Assert.True(failing.Disposed);
        Assert.Equal(1, services.Resolutions);
        Assert.Equal(1, services.Disposals);
        Assert.Throws<ObjectDisposedException>(() => candidate.AcquireLease());
        var catalog = provider.GetRequiredService<StartupActorDescriptorCatalog>();
        Assert.Equal("build-1", Assert.Single(catalog.Snapshot()).HotfixVersion);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await using (var next = await hosted.PrepareAsync(
            provider.GetRequiredService<IHotfixRuntimeAccessor>().Current, Snapshot("build-3"), deadline.Token))
        {
            await next.ActivateAsync(deadline.Token);
            await next.CommitAsync(deadline.Token);
        }
        Assert.Equal("build-3", Assert.Single(catalog.Snapshot()).HotfixVersion);
        await hosted.StopAsync(deadline.Token);
        Assert.Empty(catalog.Snapshot());
    }

    private sealed class CandidateServices : IServiceProvider, IDisposable
    {
        public int Resolutions, Disposals;
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(ILakonaTimerBackend) && ++Resolutions > 1)
                throw new InvalidOperationException("Candidate scope cannot be built twice.");
            return null;
        }

        public void Dispose() => Disposals++;
    }

    private sealed class RejectingParticipant(bool cancel)
        : IHotfixRuntimePublicationParticipant, IHotfixRuntimePublicationTransaction
    {
        private HotfixRuntimeSnapshot? prepared;
        public bool RolledBackOnCandidate, Disposed;

        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
            HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken)
        {
            Assert.NotSame(candidate, HotfixDispatchRuntimeScope.CurrentSnapshot);
            prepared = candidate;
            return ValueTask.FromResult<IHotfixRuntimePublicationTransaction>(this);
        }

        public ValueTask ActivateAsync(CancellationToken cancellationToken)
        {
            Assert.Same(prepared, HotfixDispatchRuntimeScope.CurrentSnapshot);
            if (cancel) throw new OperationCanceledException(cancellationToken);
            throw new InvalidOperationException("activation failed");
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Rejected publication must not commit.");

        public ValueTask RollbackAsync(CancellationToken cancellationToken)
        {
            RolledBackOnCandidate = ReferenceEquals(prepared, HotfixDispatchRuntimeScope.CurrentSnapshot);
            if (!cancel) throw new InvalidOperationException("rollback failed");
            return default;
        }

        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    private static ServiceProvider CreateProvider(
        IReadOnlyList<string> actorHosts,
        IClusterNodeDescriptorRefresher? refresher = null)
    {
        var services = new ServiceCollection();
        var roles = actorHosts.Count == 0 ? Array.Empty<string>() : ["data"];
        services.AddSingleton(new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "node-a", Roles = roles }
        });
        services.AddSingleton(new NodeRoleCatalog(roles, [typeof(MatchmakingActor)]));
        services.AddLakonaGameServer();
        services.UseReadySingleNodeMembership("node-a");
        services.RemoveAll<IDistributedWorkAdmissionGate>();
        services.RemoveAll<IClusterNodeDescriptorRefresher>();
        services.AddSingleton<IClusterNodeDescriptorRefresher>(refresher ?? new NoopRefresher());
        var snapshot = Snapshot("build-1");
        services.AddSingleton<IHotfixRuntimeAccessor>(new FixedAccessor(snapshot));
        var provider = services.BuildServiceProvider();
        var local = provider.GetRequiredService<IClusterMembership>().Current.Members.Single().Reference;
        provider.GetRequiredService<LocalActorNodeIdentity>().Observe(local);
        return provider;
    }

    private static HotfixRuntimeSnapshot Snapshot(string sourceVersion) => new(
            new NoopInvoker(),
            new EmptyProvider(),
            [ActorStartupDeclaration.Create<MatchmakingActor, string>(static context => context.Candidates[0])],
            sourceVersion);

    [ActorName("matchmaking")]
    [NodeRole("data")]
    private sealed class MatchmakingActor : IActor { }
    private sealed class NoopRefresher : IClusterNodeDescriptorRefresher
    {
        public ValueTask RefreshAsync(CancellationToken cancellationToken = default) => default;
        public ValueTask MarkUnavailableAsync() => default;
    }
    private sealed class RecordingRefresher : IClusterNodeDescriptorRefresher
    {
        private int _refreshCount;
        public StartupActorDescriptorCatalog? Catalog { get; set; }
        public int? FailOnRefresh { get; init; }
        public bool WasMarkedUnavailable { get; private set; }
        public List<IReadOnlyList<StartupActorDescriptor>> Published { get; } = [];
        public ValueTask RefreshAsync(CancellationToken cancellationToken = default)
        {
            _refreshCount++;
            if (_refreshCount == FailOnRefresh) throw new InvalidOperationException("refresh failed");
            Published.Add(Catalog?.Snapshot() ?? []);
            return default;
        }
        public ValueTask MarkUnavailableAsync()
        {
            WasMarkedUnavailable = true;
            return default;
        }
    }
    private sealed class FixedAccessor(HotfixRuntimeSnapshot snapshot) : IHotfixRuntimeAccessor { public HotfixRuntimeSnapshot Current => snapshot; }
    private sealed class EmptyProvider : IServiceProvider { public object? GetService(Type serviceType) => null; }
    private sealed class NoopInvoker : IHotfixServiceInvoker
    {
        public ValueTask<TResult> InvokeHttpAsync<TArg, TResult>(int endpointSlot, TArg arg, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask InvokeAsync<TContract, TArg>(int methodId, TArg arg, CancellationToken cancellationToken = default) => default;
        public ValueTask<TResult> InvokeAsync<TContract, TArg, TResult>(int methodId, TArg arg, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
