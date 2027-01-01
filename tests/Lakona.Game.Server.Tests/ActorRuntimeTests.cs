using Microsoft.Extensions.DependencyInjection;
using Lakona.Game.Cluster;
using Lakona.Game.Cluster.Rpc;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;
using GameActor = Lakona.Game.Server.Actors.Actor;

namespace Lakona.Game.Server.Tests;

public sealed class ActorRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_cancellation_does_not_cancel_accepted_work(bool queued)
    {
        var token = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("cancel/accepted");
        await hosting.CreateAsync<CounterActor>(id, token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task? blocker = null;
        try
        {
            if (queued)
            {
                blocker = runtime.TellAsync<CounterActor>(id, async (_, _) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                }, token).AsTask();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
            }

            var call = runtime.AskAsync<CounterActor, int>(id, async (_, executionToken) =>
            {
                Assert.False(executionToken.CanBeCanceled);
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                completed.TrySetResult();
                return 1;
            }, caller.Token).AsTask();
            if (queued)
            {
                Assert.True(runtime.TryGetMailboxMetrics(id, out var metrics));
                Assert.Equal(1, metrics.QueuedCount);
            }
            else
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
            }

            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.False(completed.Task.IsCompleted);
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
        }
        finally
        {
            release.TrySetResult();
            if (blocker is not null) await blocker.WaitAsync(TimeSpan.FromSeconds(2), token);
        }

        var invoked = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runtime.AskAsync<CounterActor, int>(id, (_, _) =>
            {
                invoked = true;
                return new ValueTask<int>(1);
            }, caller.Token));
        Assert.False(invoked);
    }

    [Fact]
    public void Actor_base_exposes_no_overridable_lifecycle_methods()
    {
        var methods = typeof(GameActor).GetMethods(
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);

        Assert.DoesNotContain(methods, static method =>
            method.IsVirtual && method.Name is "OnActivateAsync" or "OnDeactivateAsync");
    }

    [Fact]
    public async Task ActorRuntime_supports_typed_actor_base()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("room/alpha");

        await hosting.CreateAsync<TypedRoomActor>(id, cancellationToken);

        var result = await runtime.AskAsync<TypedRoomActor, string>(
            id,
            static (actor, ct) => actor.EchoAsync("joined", ct),
            cancellationToken);

        Assert.Equal("room/alpha:joined", result);
    }

    [Fact]
    public void AddLakonaGameServerActors_registers_LakonaActor_backed_runtime()
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();

        Assert.IsType<ActorActivationCatalog>(provider.GetRequiredService<IActorRuntime>());
        Assert.NotNull(provider.GetRequiredService<ActorActivationCatalog>());
    }

    [Fact]
    public void AddLakonaGameServerActors_registers_only_process_local_actor_services()
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();

        Assert.Null(provider.GetService<IClusterMembership>());
        Assert.Null(provider.GetService<ClusterRpcChannel>());
        Assert.Null(provider.GetService<IClusterActorTransport>());
        Assert.NotNull(provider.GetRequiredService<IActorRuntime>());
        Assert.Null(provider.GetService<IActorDirectory>());
        Assert.Same(
            provider.GetRequiredService<ActorActivationCatalog>(),
            provider.GetRequiredService<IActorPlacementService>());
    }

    [Fact]
    public async Task Local_actor_placement_create_rejects_an_existing_actor()
    {
        await using var provider = CreateProvider();
        var placement = provider.GetRequiredService<IActorPlacementService>();
        var actorId = ActorId.From("local-existing-create");

        await placement.PlaceAsync<TestActor, ActorId>(
            actorId,
            ActorPlacementCreateMode.Create,
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<ActorPlacementException>(async () =>
            await placement.PlaceAsync<TestActor, ActorId>(
                actorId,
                ActorPlacementCreateMode.Create,
                TestContext.Current.CancellationToken));

        Assert.Equal(actorId, exception.ActorId);
        Assert.Contains("already hosted locally", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_actor_placement_ensure_returns_an_existing_actor()
    {
        await using var provider = CreateProvider();
        var placement = provider.GetRequiredService<IActorPlacementService>();
        var actorId = ActorId.From("local-existing-ensure");
        var created = await placement.PlaceAsync<TestActor, ActorId>(
            actorId,
            ActorPlacementCreateMode.Create,
            TestContext.Current.CancellationToken);

        var existing = await placement.PlaceAsync<TestActor, ActorId>(
            actorId,
            ActorPlacementCreateMode.Ensure,
            TestContext.Current.CancellationToken);

        Assert.Equal(created.ActorId, existing.ActorId);
        Assert.Null(existing.Activation);
        Assert.Equal(new NodeId("local"), existing.Owner);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestDeactivation_destroys_actor_after_successful_turn(bool nested)
    {
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("self-deactivate-success");
        await hosting.CreateAsync<SelfDeactivatingActor>(actorId, TestContext.Current.CancellationToken);

        var reply = await runtime.AskAsync<SelfDeactivatingActor, string>(
            actorId,
            (actor, ct) => nested
                ? runtime.AskAsync<SelfDeactivatingActor, string>(actorId, static (self, _) => self.CompleteAsync(), ct)
                : actor.CompleteAsync(),
            TestContext.Current.CancellationToken);

        Assert.Equal("completed", reply);
        await WaitForAsync(
            () => Task.FromResult(runtime.GetState(actorId)),
            static state => state == ActorState.Dead,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RequestDeactivation_is_discarded_when_turn_fails()
    {
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("self-deactivate-failure");
        await hosting.CreateAsync<SelfDeactivatingActor>(actorId, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.TellAsync<SelfDeactivatingActor>(
                actorId,
                static (actor, _) => actor.FailAsync(),
                TestContext.Current.CancellationToken));

        Assert.Equal(ActorState.Active, runtime.GetState(actorId));
    }

    [Fact]
    public async Task RequestDeactivation_logs_stop_hook_failure_and_finishes_cleanup()
    {
        var dispatcher = new TestActorLifecycleDispatcher(throwOnStop: true);
        await using var provider = CreateProvider(dispatcher);
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var actorId = ActorId.From("self-deactivate-stop-failure");
        await hosting.CreateAsync<SelfDeactivatingActor>(actorId, TestContext.Current.CancellationToken);

        await runtime.TellAsync<SelfDeactivatingActor>(
            actorId,
            static async (actor, _) => { await actor.CompleteAsync(); },
            TestContext.Current.CancellationToken);

        await WaitForAsync(
            () => Task.FromResult((dispatcher.StopCount, runtime.GetState(actorId))),
            static state => state.StopCount > 0 && state.Item2 == ActorState.Dead,
            TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
            await runtime.AskAsync<SelfDeactivatingActor, string>(
                actorId,
                static (_, _) => new ValueTask<string>("unreachable"),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AddLakonaGameServerActors_reads_configuration_options()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Actors:MailboxCapacity"] = "12",
                ["Lakona:Actors:CallTimeoutSeconds"] = "5",
                ["Lakona:Actors:DeactivationTimeoutSeconds"] = "7",
                ["Lakona:Actors:SlowMessageThresholdSeconds"] = "1"
            })
            .Build();

        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(configuration)
            .BuildServiceProvider();

        var options = provider.GetRequiredService<ActorRuntimeOptions>();
        Assert.Equal(12, options.MailboxCapacity);
        Assert.Equal(TimeSpan.FromSeconds(5), options.CallTimeout);
        Assert.Equal(TimeSpan.FromSeconds(7), options.DeactivationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1), options.SlowMessageThreshold);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ActorRuntime_rejects_non_positive_mailbox_capacity(int capacity)
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options => options.MailboxCapacity = capacity)
            .BuildServiceProvider();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => provider.GetRequiredService<IActorRuntime>());

        Assert.Contains("MailboxCapacity", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ActorRuntime_rejects_non_positive_slow_message_threshold(int milliseconds)
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(
                options => options.SlowMessageThreshold = TimeSpan.FromMilliseconds(milliseconds))
            .BuildServiceProvider();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => provider.GetRequiredService<IActorRuntime>());

        Assert.Contains("SlowMessageThreshold", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ActorRuntime_rejects_non_positive_call_timeout(int milliseconds)
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(
                options => options.CallTimeout = TimeSpan.FromMilliseconds(milliseconds))
            .BuildServiceProvider();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => provider.GetRequiredService<IActorRuntime>());

        Assert.Contains("CallTimeout", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ActorRuntime_rejects_non_positive_deactivation_timeout(int milliseconds)
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(
                options => options.DeactivationTimeout = TimeSpan.FromMilliseconds(milliseconds))
            .BuildServiceProvider();

        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
            provider.GetRequiredService<ActorActivationCatalog>());
        Assert.Contains("DeactivationTimeout", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddLakonaGameServerActors_does_not_register_actor_directory_for_process_local_runtime()
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();

        Assert.Null(provider.GetService<IActorDirectory>());
        Assert.Null(provider.GetService<IActorDirectoryCache>());
    }

    [Fact]
    public async Task GetActiveActorIds_returns_active_actor_ids_for_requested_type()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();

        await hosting.CreateAsync<TestActor>(ActorId.From("a"), cancellationToken);
        await hosting.CreateAsync<TestActor>(ActorId.From("b"), cancellationToken);

        var ids = runtime.GetActiveActorIds(typeof(TestActor));

        Assert.Equal(new[] { "a", "b" }, ids.Select(id => id.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Actor_diagnostics_snapshot_aggregates_by_actor_type_without_actor_ids()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options => options.MailboxCapacity = 2)
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var firstSecretActorId = "secret-actor-id-a";
        var secondSecretActorId = "secret-actor-id-b";
        var firstId = ActorId.From(firstSecretActorId);
        var secondId = ActorId.From(secondSecretActorId);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await hosting.CreateAsync<BlockingActor>(firstId, cancellationToken);
        await hosting.CreateAsync<BlockingActor>(secondId, cancellationToken);

        var firstBlocking = runtime.TellAsync<BlockingActor>(
            firstId,
            (actor, ct) => actor.BlockAsync(firstEntered, release.Task, ct),
            cancellationToken).AsTask();
        var secondBlocking = runtime.TellAsync<BlockingActor>(
            secondId,
            (actor, ct) => actor.BlockAsync(secondEntered, release.Task, ct),
            cancellationToken).AsTask();
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        var firstAccepted = runtime.TryTell<BlockingActor>(
            firstId,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);
        var firstRejected = runtime.TryTell<BlockingActor>(
            firstId,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);
        var secondAccepted = runtime.TryTell<BlockingActor>(
            secondId,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);
        var secondRejected = runtime.TryTell<BlockingActor>(
            secondId,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);
        var secondRejectedAgain = runtime.TryTell<BlockingActor>(
            secondId,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);

        var snapshot = runtime.GetDiagnosticsSnapshot();
        release.SetResult();
        await Task.WhenAll(firstBlocking, secondBlocking);

        var actorType = Assert.Single(snapshot.ActorTypes);

        Assert.Equal(ActorTellResult.Accepted, firstAccepted);
        Assert.Equal(ActorTellResult.MailboxFull, firstRejected);
        Assert.Equal(ActorTellResult.Accepted, secondAccepted);
        Assert.Equal(ActorTellResult.MailboxFull, secondRejected);
        Assert.Equal(ActorTellResult.MailboxFull, secondRejectedAgain);
        Assert.Equal(typeof(BlockingActor).FullName, actorType.ActorType);
        Assert.Equal(2, actorType.ActiveCount);
        Assert.Equal(2, actorType.MailboxQueuedSum);
        Assert.Equal(1, actorType.MailboxQueuedMax);
        Assert.Equal(6, actorType.MailboxEnqueuedCount);
        Assert.Equal(3, actorType.MailboxEnqueuedMax);
        Assert.Equal(2, actorType.MailboxProcessedCount);
        Assert.Equal(1, actorType.MailboxProcessedMax);
        Assert.Equal(3, actorType.MailboxRejectedCount);
        Assert.Equal(2, actorType.MailboxRejectedMax);
        Assert.NotEqual(actorType.MailboxQueuedSum, actorType.MailboxQueuedMax);
        Assert.NotEqual(actorType.MailboxEnqueuedCount, actorType.MailboxEnqueuedMax);
        Assert.NotEqual(actorType.MailboxProcessedCount, actorType.MailboxProcessedMax);
        Assert.NotEqual(actorType.MailboxRejectedCount, actorType.MailboxRejectedMax);
        Assert.DoesNotContain(firstSecretActorId, snapshot.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecretActorId, snapshot.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dynamic_TellAsync_dispatches_to_requested_actor_type()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("dynamic");

        await hosting.CreateAsync<TestActor>(id, cancellationToken);

        await runtime.TellAsync(
            typeof(TestActor),
            id,
            static (actor, _) =>
            {
                ((TestActor)actor).Messages.Add("dynamic");
                return default;
            },
            cancellationToken);

        var messages = await runtime.AskAsync<TestActor, string[]>(
            id,
            static async (actor, _) => await actor.GetMessagesAsync(),
            cancellationToken);
        Assert.Contains("dynamic", messages);
    }

    [Fact]
    public async Task Dynamic_AskAsync_dispatches_to_requested_actor_type_and_returns_object_result()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("dynamic-ask");

        await hosting.CreateAsync<TestActor>(id, cancellationToken);

        var result = await runtime.AskAsync(
            typeof(TestActor),
            id,
            static async (actor, ct) => await ((TestActor)actor).EchoAsync("asked", ct).ConfigureAwait(false),
            cancellationToken);

        Assert.Equal("dynamic-ask:asked", result);
    }

    [Fact]
    public async Task Dynamic_AskAsync_enters_actor_mailbox_and_preserves_ordering()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("dynamic-ask-mailbox");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        var blocking = runtime.TellAsync<BlockingActor>(
            id,
            (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
            cancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        var ask = runtime.AskAsync(
            typeof(BlockingActor),
            id,
            static (actor, _) =>
            {
                var blockingActor = (BlockingActor)actor;
                blockingActor.Count++;
                return new ValueTask<object?>(blockingActor.Count);
            },
            cancellationToken).AsTask();

        await Task.Delay(50, cancellationToken);
        Assert.False(ask.IsCompleted);

        release.SetResult();
        await blocking;

        var result = await ask;

        Assert.Equal(1, result);
    }

    [Fact]
    public async Task Actor_lifecycle_creates_local_actor_explicitly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("explicit");

        await hosting.CreateAsync<TestActor>(id, cancellationToken);

        var reply = await runtime.AskAsync<TestActor, string>(
            id,
            static (actor, ct) => actor.EchoAsync("ok", ct),
            cancellationToken);

        Assert.Equal("explicit:ok", reply);
    }

    [Fact]
    public async Task Ask_does_not_create_missing_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var runtime = provider.GetRequiredService<IActorRuntime>();

        var ex = await Assert.ThrowsAnyAsync<ActorCallException>(async () =>
            await runtime.AskAsync<TestActor, string>(
                ActorId.From("missing"),
                static (actor, ct) => actor.EchoAsync("no", ct),
                cancellationToken));

        Assert.Equal(ActorCallStatus.ActorNotFound, ex.Status);
        Assert.Empty(runtime.GetActiveActorIds(typeof(TestActor)));
    }

    [Fact]
    public async Task Destroy_local_actor_removes_actor_without_recreating_it()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("destroy-me");

        await hosting.CreateAsync<TestActor>(id, cancellationToken);
        await hosting.DestroyAsync<TestActor>(id, cancellationToken);

        Assert.Empty(runtime.GetActiveActorIds(typeof(TestActor)));
    }

    [Fact]
    public void AddLakonaGameServerActors_registers_local_actor_node_identity_default()
    {
        using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();

        Assert.Equal(new NodeId("local"), provider.GetRequiredService<LocalActorNodeIdentity>().NodeId);
    }

    [Fact]
    public void AddLakonaGameServerActors_preserves_preconfigured_local_actor_node_identity()
    {
        var node = new NodeId("node-a");

        using var provider = new ServiceCollection()
            .AddSingleton(new LocalActorNodeIdentity(node))
            .AddLakonaGameServerActors()
            .BuildServiceProvider();

        Assert.Equal(node, provider.GetRequiredService<LocalActorNodeIdentity>().NodeId);
    }

    [Fact]
    public void AddLakonaGameServer_uses_configured_node_id_for_local_actor_identity()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Lakona:Node:Id"] = "battle-1"
            })
            .Build();

        using var provider = new ServiceCollection()
            .AddLakonaGameServer(configuration)
            .BuildServiceProvider();

        Assert.Equal(new NodeId("battle-1"), provider.GetRequiredService<LocalActorNodeIdentity>().NodeId);
    }

    [Fact]
    public void AddLakonaGameServer_uses_factory_registered_runtime_options_for_local_actor_identity()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(_ => new LakonaGameRuntimeOptions
            {
                Node = new LakonaGameNodeOptions
                {
                    Id = "factory-node"
                }
            })
            .AddLakonaGameServer(new LakonaGameHostingOptions())
            .BuildServiceProvider();

        Assert.Equal("factory-node", provider.GetRequiredService<LakonaGameRuntimeOptions>().Node.Id);
        Assert.Equal(new NodeId("factory-node"), provider.GetRequiredService<LocalActorNodeIdentity>().NodeId);
    }

    [Fact]
    public async Task AskAsync_runs_messages_serially_for_same_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("counter/1");
        await hosting.CreateAsync<CounterActor>(id, cancellationToken);

        var tasks = Enumerable.Range(0, 100)
            .Select(_ => runtime.AskAsync<CounterActor, int>(
                id,
                static async (actor, ct) =>
                {
                    await actor.IncrementAsync(ct);
                    return actor.Value;
                },
                cancellationToken).AsTask())
            .ToArray();

        await Task.WhenAll(tasks);

        var value = await runtime.AskAsync<CounterActor, int>(
            id,
            static (actor, _) => new ValueTask<int>(actor.Value),
            cancellationToken);

        Assert.Equal(100, value);
    }

    [Fact]
    public async Task Same_actor_reentrant_call_executes_without_deadlock()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("reentrant/1");
        await hosting.CreateAsync<ReentrantActor>(id, cancellationToken);

        var value = await runtime.AskAsync<ReentrantActor, int>(
            id,
            static (actor, ct) => actor.CallSelfAsync(ct),
            cancellationToken);

        Assert.Equal(2, value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_one_child_per_frame_can_modify_the_actor_and_nested_calls_remain_valid(bool fork)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("reentrant/branches");
        await provider.GetRequiredService<ActorActivationCatalog>().CreateAsync<CounterActor>(id, ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var value = await runtime.AskAsync<CounterActor, int>(id, async (actor, _) =>
        {
            var first = runtime.TellAsync<CounterActor>(id, async (self, token) =>
            {
                await release.Task;
                await runtime.TellAsync<CounterActor>(id, (nested, inner) => nested.IncrementAsync(inner), token);
                Assert.Same(actor, self);
            }, ct).AsTask();
            Task Increment() => runtime.TellAsync<CounterActor>(id, (self, token) => self.IncrementAsync(token), ct).AsTask();
            try
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fork ? Task.Run(Increment, ct) : Increment());
                Assert.Contains("self-call", error.Message, StringComparison.Ordinal);
                Assert.Equal(0, actor.Value);
            }
            finally { release.TrySetResult(); }
            await first;
            await Assert.ThrowsAsync<IOException>(() => runtime.TellAsync<CounterActor>(id,
                static (_, _) => throw new IOException("self-call failed"), ct).AsTask());
            await Increment();
            return actor.Value;
        }, ct);
        Assert.Equal(2, value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_accepted_child_holds_the_turn_when_its_parent_exits_early(bool fail)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("reentrant/early-return");
        await provider.GetRequiredService<ActorActivationCatalog>().CreateAsync<CounterActor>(id, ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? child = null;
        var outer = runtime.TellAsync<CounterActor>(id, (_, _) =>
        {
            child = runtime.TellAsync<CounterActor>(id, async (self, token) =>
            {
                await release.Task;
                await self.IncrementAsync(token);
            }, ct).AsTask();
            started.TrySetResult();
            if (fail) throw new IOException("parent failed");
            return default;
        }, ct).AsTask();
        Task<int> next;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            next = runtime.AskAsync<CounterActor, int>(id, (self, _) => new(self.Value), ct).AsTask();
            Assert.False(outer.IsCompleted);
            Assert.False(next.IsCompleted);
        }
        finally { release.TrySetResult(); }
        if (fail) await Assert.ThrowsAsync<IOException>(() => outer);
        else await outer;
        await child!;
        Assert.Equal(1, await next.WaitAsync(TimeSpan.FromSeconds(3), ct));
    }

    [Fact]
    public async Task Background_self_call_captured_from_completed_turn_waits_for_mailbox()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("reentrant/background");
        var startBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? backgroundCall = null;
        await hosting.CreateAsync<EscapedSelfCallActor>(id, cancellationToken);

        try
        {
            await runtime.TellAsync<EscapedSelfCallActor>(
                    id,
                    (actor, _) =>
                    {
                        backgroundCall = actor.StartBackgroundSelfCall(startBackground.Task);
                        return default;
                    },
                    cancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            var blocking = runtime.TellAsync<EscapedSelfCallActor>(
                id,
                (actor, ct) => actor.BlockAsync(blockingEntered, releaseBlocking.Task, ct),
                cancellationToken).AsTask();
            await blockingEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            startBackground.SetResult();
            var pendingBackground = Assert.IsAssignableFrom<Task>(backgroundCall);
            await Assert.ThrowsAsync<TimeoutException>(
                () => pendingBackground.WaitAsync(TimeSpan.FromMilliseconds(100), cancellationToken));

            releaseBlocking.SetResult();
            await Task.WhenAll(blocking, pendingBackground)
                .WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

            var value = await runtime.AskAsync<EscapedSelfCallActor, int>(
                id,
                static (actor, _) => new ValueTask<int>(actor.Value),
                cancellationToken);
            Assert.Equal(1, value);
        }
        finally
        {
            startBackground.TrySetResult();
            releaseBlocking.TrySetResult();
        }
    }

    [Fact]
    public async Task Same_actor_id_cannot_be_reused_for_different_actor_type()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var id = ActorId.From("shared/1");

        await hosting.CreateAsync<CounterActor>(id, cancellationToken);

        await Assert.ThrowsAsync<ActorHostingTypeMismatchException>(async () =>
            await hosting.EnsureAsync<ReentrantActor>(id, cancellationToken));
    }

    [Fact]
    public async Task Slow_message_diagnostic_maps_LakonaActor_event_to_LakonaGame_actor_id()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var observed = new TaskCompletionSource<ActorSlowMessageDiagnostic>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var id = ActorId.From("slow/1");

        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options =>
            {
                options.SlowMessageThreshold = TimeSpan.FromMilliseconds(1);
                options.SlowMessageHandler = diagnostic => observed.TrySetResult(diagnostic);
            })
            .BuildServiceProvider();

        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        await hosting.CreateAsync<SlowActor>(id, cancellationToken);

        await runtime.TellAsync<SlowActor>(
            id,
            static (actor, ct) => actor.DelayAsync(TimeSpan.FromMilliseconds(50), ct),
            cancellationToken);

        var diagnostic = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        Assert.Equal(id, diagnostic.ActorId);
        Assert.True(diagnostic.Elapsed >= TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Call_timeout_diagnostic_maps_reason_and_actor_ids()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var observed = new TaskCompletionSource<ActorCallTimeoutDiagnostic>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var id = ActorId.From("timeout/1");

        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options =>
            {
                options.CallTimeoutHandler = diagnostic => observed.TrySetResult(diagnostic);
            })
            .BuildServiceProvider();

        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        await hosting.CreateAsync<SlowActor>(id, cancellationToken);
        provider.GetRequiredService<ActorRuntimeOptions>().CallTimeout = TimeSpan.FromMilliseconds(20);

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await runtime.AskAsync<SlowActor, int>(
                id,
                static async (actor, ct) =>
                {
                    await actor.DelayAsync(TimeSpan.FromMilliseconds(200), ct);
                    return 1;
                },
                cancellationToken));

        var diagnostic = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        Assert.Equal(id, diagnostic.Target);
        Assert.Equal(ActorCallTimeoutReason.ResponseTimeout, diagnostic.Reason);
    }

    [Fact]
    public async Task TryTell_returns_mailbox_full_without_waiting_for_capacity()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = ActorId.From("backpressure/1");

        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options => options.MailboxCapacity = 2)
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        var blocking = runtime.TellAsync<BlockingActor>(
            id,
            (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
            cancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        var first = runtime.TryTell<BlockingActor>(
            id,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);
        var second = runtime.TryTell<BlockingActor>(
            id,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);

        release.SetResult();
        await blocking;

        var count = await runtime.AskAsync<BlockingActor, int>(
            id,
            static (actor, _) => new ValueTask<int>(actor.Count),
            cancellationToken);

        Assert.Equal(ActorTellResult.Accepted, first);
        Assert.Equal(ActorTellResult.MailboxFull, second);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task StopAsync_drains_and_removes_actor_from_runtime_registry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("stop/1");
        await hosting.CreateAsync<CounterActor>(id, cancellationToken);

        await runtime.TellAsync<CounterActor>(
            id,
            static async (actor, ct) =>
            {
                await actor.IncrementAsync(ct);
            },
            cancellationToken);

        await hosting.DestroyAsync<CounterActor>(id, cancellationToken);

        var ex = await Assert.ThrowsAnyAsync<ActorCallException>(async () =>
            await runtime.AskAsync<CounterActor, int>(
                id,
                static (actor, _) => new ValueTask<int>(actor.Value),
                cancellationToken));

        Assert.Equal(ActorCallStatus.ActorNotFound, ex.Status);
    }

    [Fact]
    public async Task StopAsync_with_timeout_returns_timed_out_when_actor_does_not_drain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options =>
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(100))
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("stop-timeout/1");
        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        var blocking = runtime.TellAsync<BlockingActor>(
            id,
            (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
            cancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        try
        {
            await Assert.ThrowsAsync<ActorHostingStopException>(async () =>
                await hosting.DestroyAsync<BlockingActor>(id, cancellationToken));
        }
        finally
        {
            release.TrySetResult();
        }

        await blocking;

        Assert.Equal(ActorState.Draining, runtime.GetState(id));
        await hosting.DestroyAsync<BlockingActor>(id, cancellationToken);
        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        Assert.Contains(id, runtime.GetActiveActorIds(typeof(BlockingActor)));
    }

    [Fact]
    public async Task Stop_rejects_new_calls_without_reactivation_and_reports_TryTell_dead_letter()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new DeactivationGate();
        var dispatcher = new TestActorLifecycleDispatcher(gate.Entered, gate.Release);
        var deadLetter = new TaskCompletionSource<ActorDeadLetterDiagnostic>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new ServiceCollection()
            .AddSingleton(gate)
            .AddLakonaGameServerActors(options => options.DeadLetterHandler = diagnostic =>
            {
                if (diagnostic.Target == ActorId.From("stop/admission"))
                {
                    deadLetter.TrySetResult(diagnostic);
                }
            })
            .AddSingleton<IActorLifecycleDispatcher>(dispatcher)
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("stop/admission");
        await hosting.CreateAsync<BlockingDeactivationActor>(id, cancellationToken);

        var destroy = hosting.DestroyAsync<BlockingDeactivationActor>(id, cancellationToken).AsTask();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            Assert.True(runtime.TryGetMailboxMetrics(id, out var before));

            var tellResult = runtime.TryTell<BlockingDeactivationActor>(
                id,
                static (actor, _) =>
                {
                    actor.Value++;
                    return default;
                },
                cancellationToken);

            Assert.Equal(ActorTellResult.ActorUnavailable, tellResult);
            Assert.True(runtime.TryGetMailboxMetrics(id, out var after));
            Assert.Equal(before.RejectedCount + 1, after.RejectedCount);
            var diagnostic = await deadLetter.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            Assert.Equal(id, diagnostic.Target);
            Assert.Equal("Actor is stopping.", diagnostic.Reason);

            await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
                await runtime.TellAsync<BlockingDeactivationActor>(
                    id,
                    static (actor, _) =>
                    {
                        actor.Value++;
                        return default;
                    },
                    cancellationToken));
            await Assert.ThrowsAsync<ActorNotFoundException>(async () =>
                await runtime.AskAsync<BlockingDeactivationActor, int>(
                    id,
                    static (actor, _) => new ValueTask<int>(actor.Value),
                    cancellationToken));
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        await destroy;
        Assert.Equal(1, dispatcher.StopCount);
    }

    [Fact]
    public async Task Runtime_rejects_operations_after_disposal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var runtime = provider.GetRequiredService<ActorActivationCatalog>();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        await runtime.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => runtime.GetState(ActorId.From("disposed/state")));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await hosting.CreateAsync<CounterActor>(ActorId.From("disposed/create"), cancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await runtime.TellAsync<CounterActor>(
                ActorId.From("disposed/tell"),
                static (_, _) => default,
                cancellationToken));
    }

    [Fact]
    public async Task Runtime_disposal_racing_actor_construction_does_not_leak_actor()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var gate = new ConstructionGate();
        await using var provider = new ServiceCollection()
            .AddSingleton(gate)
            .AddLakonaGameServerActors()
            .BuildServiceProvider();
        var runtime = provider.GetRequiredService<ActorActivationCatalog>();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var id = ActorId.From("disposed/race");

        var create = Task.Run(
            async () => await hosting.CreateAsync<ConstructionBlockedActor>(id, cancellationToken),
            cancellationToken);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        try
        {
            await runtime.DisposeAsync();
        }
        finally
        {
            gate.Release.TrySetResult();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => create);
        Assert.Throws<ObjectDisposedException>(() => runtime.TryGetMailboxMetrics(id, out _));
    }

    [Fact]
    public async Task TryGetMailboxMetrics_returns_LakonaGame_owned_metrics_snapshot()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = ActorId.From("metrics/1");

        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options => options.MailboxCapacity = 3)
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();

        Assert.False(runtime.TryGetMailboxMetrics(id, out _));
        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        var blocking = runtime.TellAsync<BlockingActor>(
            id,
            (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
            cancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        var tellResult = runtime.TryTell<BlockingActor>(
            id,
            static (actor, _) =>
            {
                actor.Count++;
                return default;
            },
            cancellationToken);

        Assert.True(runtime.TryGetMailboxMetrics(id, out var metrics));
        Assert.Equal(ActorTellResult.Accepted, tellResult);
        Assert.Equal(3, metrics.Capacity);
        Assert.True(metrics.QueuedCount >= 1);
        Assert.True(metrics.EnqueuedCount >= 2);
        Assert.False(metrics.IsCompleted);

        release.SetResult();
        await blocking;
    }

    [Fact]
    public async Task StopAsync_runs_actor_stop_hook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new TestActorLifecycleDispatcher();
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .AddSingleton<IActorLifecycleDispatcher>(dispatcher)
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var id = ActorId.From("deactivate/1");

        await hosting.CreateAsync<DeactivationActor>(id, cancellationToken);

        await hosting.DestroyAsync<DeactivationActor>(id, cancellationToken);

        Assert.Equal(1, dispatcher.StopCount);
    }

    [Fact]
    public async Task RuntimeDispose_does_not_run_actor_stop_hook()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var dispatcher = new TestActorLifecycleDispatcher();
        await using (var provider = new ServiceCollection()
            .AddLakonaGameServerActors()
            .AddSingleton<IActorLifecycleDispatcher>(dispatcher)
            .BuildServiceProvider())
        {
            var hosting = provider.GetRequiredService<ActorActivationCatalog>();
            await hosting.CreateAsync<DeactivationActor>(
                ActorId.From("dispose-no-deactivate/1"),
                cancellationToken);
        }

        Assert.Equal(0, dispatcher.StopCount);
    }

    [Fact]
    public async Task StopAsync_with_timeout_returns_timed_out_when_mailbox_cannot_drain()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options =>
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(100))
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var id = ActorId.From("deactivate-timeout/1");
        await hosting.CreateAsync<DeactivationActor>(id, cancellationToken);

        var blocking = runtime.TellAsync<DeactivationActor>(
            id,
            (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
            cancellationToken).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);

        await Assert.ThrowsAsync<ActorHostingStopException>(async () =>
            await hosting.DestroyAsync<DeactivationActor>(id, cancellationToken));

        release.SetResult();
        await blocking;

        Assert.Empty(runtime.GetActiveActorIds(typeof(DeactivationActor)));
    }

    [Fact]
    public async Task Cross_actor_circular_call_is_rejected_by_public_actor_id()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        var firstId = ActorId.From("circle/a");
        var secondId = ActorId.From("circle/b");
        await hosting.CreateAsync<CircularActorA>(firstId, cancellationToken);
        await hosting.CreateAsync<CircularActorB>(secondId, cancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.AskAsync<CircularActorA, int>(
                firstId,
                (actor, ct) => actor.CallAsync(secondId, ct),
                cancellationToken));

        Assert.Contains(firstId.Value, exception.Message, StringComparison.Ordinal);
        Assert.Contains(secondId.Value, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Call_waiting_for_mailbox_capacity_reports_queue_timeout()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<ActorCallTimeoutDiagnostic>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var id = ActorId.From("queue-timeout/1");
        var attempts = 0;
        var reports = 0;

        await using var provider = new ServiceCollection()
            .AddLakonaGameServerActors(options =>
            {
                options.MailboxCapacity = 1;
                options.CallTimeoutHandler = diagnostic =>
                {
                    Interlocked.Increment(ref reports);
                    observed.TrySetResult(diagnostic);
                };
            })
            .BuildServiceProvider();
        var hosting = provider.GetRequiredService<ActorActivationCatalog>();
        var runtime = provider.GetRequiredService<IActorRuntime>();
        await hosting.CreateAsync<BlockingActor>(id, cancellationToken);

        ActorTellResult blocking;
        do
        {
            blocking = runtime.TryTell<BlockingActor>(
                id,
                (actor, ct) => actor.BlockAsync(entered, release.Task, ct),
                cancellationToken);
            if (blocking == ActorTellResult.MailboxFull)
            {
                await Task.Delay(10, cancellationToken);
            }
        }
        while (blocking == ActorTellResult.MailboxFull);

        Assert.Equal(ActorTellResult.Accepted, blocking);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        provider.GetRequiredService<ActorRuntimeOptions>().CallTimeout = TimeSpan.FromMilliseconds(50);

        TimeoutException failure;
        try
        {
            failure = await Assert.ThrowsAsync<TimeoutException>(async () =>
                await runtime.AskAsync<BlockingActor, int>(id, (_, _) =>
                    new ValueTask<int>(Interlocked.Increment(ref attempts)), cancellationToken));
        }
        finally
        {
            release.TrySetResult();
        }
        var diagnostic = await observed.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        provider.GetRequiredService<ActorRuntimeOptions>().CallTimeout = TimeSpan.FromSeconds(5);
        await runtime.TellAsync<BlockingActor>(id, static (_, _) => default, cancellationToken);
        Assert.Equal(0, attempts);
        Assert.Equal(1, reports);

        // Match this exact exception only. Never suppress other tasks' failures.
        var duplicates = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            if (args.Exception.InnerExceptions.Contains(failure)) Interlocked.Increment(ref duplicates);
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.Equal(0, Volatile.Read(ref duplicates));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.Equal(id, diagnostic.Target);
        Assert.Equal(ActorCallTimeoutReason.QueueTimeout, diagnostic.Reason);
        Assert.Equal(TimeSpan.FromMilliseconds(50), diagnostic.Timeout);
    }

    private sealed class CounterActor : GameActor
    {
        public int Value { get; private set; }

        public async ValueTask IncrementAsync(CancellationToken cancellationToken)
        {
            var before = Value;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Value = before + 1;
        }
    }

    private sealed class CircularActorA : GameActor
    {
        public ValueTask<int> CallAsync(ActorId target, CancellationToken cancellationToken)
        {
            return Context.Runtime.AskAsync<CircularActorB, int>(
                target,
                static (actor, ct) => actor.CallBackAsync(ActorId.From("circle/a"), ct),
                cancellationToken);
        }
    }

    private sealed class CircularActorB : GameActor
    {
        public ValueTask<int> CallBackAsync(ActorId target, CancellationToken cancellationToken)
        {
            return Context.Runtime.AskAsync<CircularActorA, int>(
                target,
                static (_, _) => new ValueTask<int>(1),
                cancellationToken);
        }
    }

    private sealed class TestActor : GameActor
    {
        public List<string> Messages { get; } = [];

        public ValueTask<string> EchoAsync(string value, CancellationToken cancellationToken = default)
        {
            return new ValueTask<string>($"{Context.Id.Value}:{value}");
        }

        public async ValueTask<string[]> GetMessagesAsync()
        {
            await Task.Yield();
            return Messages.ToArray();
        }
    }

    private sealed class SelfDeactivatingActor : GameActor
    {
        public ValueTask<string> CompleteAsync()
        {
            Context.RequestDeactivation();
            return new ValueTask<string>("completed");
        }

        public ValueTask FailAsync()
        {
            Context.RequestDeactivation();
            throw new InvalidOperationException("turn failed");
        }
    }

    private sealed class ReentrantActor : GameActor
    {
        private int _value;

        public async ValueTask<int> CallSelfAsync(CancellationToken cancellationToken)
        {
            _value++;
            await Context.Runtime.TellAsync<ReentrantActor>(
                Context.Id,
                static (actor, _) =>
                {
                    actor._value++;
                    return default;
                },
                cancellationToken);

            return _value;
        }
    }

    private sealed class EscapedSelfCallActor : GameActor
    {
        public int Value { get; private set; }

        public Task StartBackgroundSelfCall(Task start)
        {
            return Task.Run(async () =>
            {
                await start;
                await Context.Runtime.TellAsync<EscapedSelfCallActor>(
                    Context.Id,
                    static (actor, _) =>
                    {
                        actor.Value++;
                        return default;
                    });
            });
        }

        public async ValueTask BlockAsync(
            TaskCompletionSource entered,
            Task release,
            CancellationToken cancellationToken)
        {
            entered.SetResult();
            await release.WaitAsync(cancellationToken);
        }
    }

    private sealed class SlowActor : GameActor
    {
        public async ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
        }
    }

    private sealed class BlockingActor : GameActor
    {
        public int Count { get; set; }

        public async ValueTask BlockAsync(
            TaskCompletionSource entered,
            Task release,
            CancellationToken cancellationToken)
        {
            entered.SetResult();
            await release.WaitAsync(cancellationToken);
        }
    }

    private sealed class TimerActor : GameActor
    {
        public int Ticks { get; set; }
    }

    private sealed class DeactivationActor : GameActor
    {
        public async ValueTask BlockAsync(
            TaskCompletionSource entered,
            Task release,
            CancellationToken cancellationToken)
        {
            entered.SetResult();
            await release.WaitAsync(cancellationToken);
        }
    }

    private sealed class BlockingDeactivationActor : GameActor
    {
        public int Value { get; set; }
    }

    private sealed class TestActorLifecycleDispatcher(
        TaskCompletionSource? stopEntered = null,
        TaskCompletionSource? stopRelease = null,
        bool throwOnStop = false) : IActorLifecycleDispatcher
    {
        public int StopCount { get; private set; }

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
            StopCount++;
            stopEntered?.TrySetResult();
            if (stopRelease is not null)
            {
                await stopRelease.Task.WaitAsync(cancellationToken);
            }

            if (throwOnStop)
            {
                throw new InvalidOperationException("stop failed");
            }
        }
    }

    private sealed class DeactivationGate
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

    }

    private sealed class ConstructionBlockedActor : GameActor
    {
        public ConstructionBlockedActor(ConstructionGate gate)
        {
            gate.Entered.TrySetResult();
            gate.Release.Task.GetAwaiter().GetResult();
        }
    }

    private sealed class ConstructionGate
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task<T> WaitForAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        while (true)
        {
            var value = await read();

            if (predicate(value))
            {
                return value;
            }

            await Task.Delay(10, linked.Token);
        }
    }

    private static ServiceProvider CreateProvider(IActorLifecycleDispatcher? lifecycleDispatcher = null)
    {
        var services = new ServiceCollection()
            .AddLakonaGameServerActors();
        if (lifecycleDispatcher is not null)
        {
            services.AddSingleton(lifecycleDispatcher);
        }

        return services.BuildServiceProvider();
    }
}

public readonly record struct RuntimeRoomId(string Value);

public sealed class TypedRoomActor : Actor<RuntimeRoomId>
{
    public ValueTask<string> EchoAsync(string value, CancellationToken cancellationToken = default)
    {
        return new ValueTask<string>($"{Context.Id.Value}:{value}");
    }
}
