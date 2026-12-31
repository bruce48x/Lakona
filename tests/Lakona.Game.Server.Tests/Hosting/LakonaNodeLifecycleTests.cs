using Microsoft.Extensions.Options;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed class LakonaNodeLifecycleTests
{
    [Theory]
    [InlineData(-20000L)]
    [InlineData(long.MaxValue)]
    public async Task Invalid_shutdown_timeout_fails_before_entering_any_stage(long ticks)
    {
        var events = new List<string>();
        var lifecycle = new LakonaNodeLifecycle(
            [Participant("components", LakonaNodeLifecycleStage.Hotfix, events)],
            NullLogger<LakonaNodeLifecycle>.Instance,
            Options.Create(new HostOptions { ShutdownTimeout = TimeSpan.FromTicks(ticks) }));

        var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Equal("HostOptions.ShutdownTimeout", error.ParamName);
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);
        Assert.Empty(events);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(4294967294L)]
    public async Task Rollback_uses_validated_timeout_even_if_options_change_during_start(long milliseconds)
    {
        var options = new HostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(milliseconds) };
        var failure = new InvalidOperationException("startup failed");
        var stopped = false;
        var lifecycle = new LakonaNodeLifecycle(
            [new DelegateParticipant("components", LakonaNodeLifecycleStage.Hotfix,
                _ =>
                {
                    options.ShutdownTimeout = TimeSpan.MaxValue;
                    throw failure;
                },
                _ => { stopped = true; return Task.CompletedTask; })],
            NullLogger<LakonaNodeLifecycle>.Instance, Options.Create(options));

        var error = await Record.ExceptionAsync(() => lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.True(stopped);
    }

    [Fact]
    public async Task Later_start_failure_shares_one_rollback_deadline_across_stages()
    {
        var failure = new InvalidOperationException("membership failed");
        var events = new List<string>();
        CancellationToken firstToken = default, lastToken = default;
        var lifecycle = new LakonaNodeLifecycle(
        [
            new DelegateParticipant("components", LakonaNodeLifecycleStage.Hotfix,
                _ => Task.CompletedTask, token =>
                {
                    events.Add("components");
                    lastToken = token;
                    return Task.CompletedTask;
                }),
            new DelegateParticipant("membership", LakonaNodeLifecycleStage.Membership,
                _ => throw failure, async token =>
                {
                    events.Add("membership");
                    firstToken = token;
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                })
        ], NullLogger<LakonaNodeLifecycle>.Instance,
            Options.Create(new HostOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(100) }));

        var error = await Record.ExceptionAsync(() => lifecycle.StartAsync(TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.Equal(new[] { "membership", "components" }, events);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Equal(firstToken, lastToken);
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public async Task Stop_makes_membership_non_routable_before_actor_cleanup_and_keeps_directory_available()
    {
        var membershipRoutable = true;
        var directoryAvailable = false;
        var actorCleanupObserved = false;
        var lifecycle = Create(
            new DelegateParticipant(
                "membership",
                LakonaNodeLifecycleStage.Membership,
                _ => Task.CompletedTask,
                _ => Task.CompletedTask),
            new DelegateParticipant(
                "actor-directory",
                LakonaNodeLifecycleStage.ActorDirectory,
                _ =>
                {
                    directoryAvailable = true;
                    return Task.CompletedTask;
                },
                _ =>
                {
                    directoryAvailable = false;
                    return Task.CompletedTask;
                }),
            new DelegateParticipant(
                "actor-activations",
                LakonaNodeLifecycleStage.ActorActivations,
                _ => Task.CompletedTask,
                _ =>
                {
                    Assert.False(membershipRoutable);
                    Assert.True(directoryAvailable);
                    actorCleanupObserved = true;
                    return Task.CompletedTask;
                }),
            new DelegateParticipant(
                "membership-stopping",
                LakonaNodeLifecycleStage.MembershipStopping,
                _ => Task.CompletedTask,
                _ =>
                {
                    membershipRoutable = false;
                    return Task.CompletedTask;
                }));

        await lifecycle.StartAsync(TestContext.Current.CancellationToken);
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(actorCleanupObserved);
        Assert.False(directoryAvailable);
    }

    [Fact]
    public async Task Start_runs_stages_in_order_and_stop_runs_started_participants_in_reverse()
    {
        var events = new List<string>();
        var lifecycle = Create(
            Participant("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping, events),
            Participant("startup-actors", LakonaNodeLifecycleStage.StartupActors, events),
            Participant("actor-directory", LakonaNodeLifecycleStage.ActorDirectory, events),
            Participant("actor-activations", LakonaNodeLifecycleStage.ActorActivations, events),
            Participant("rpc", LakonaNodeLifecycleStage.ClusterTransport, events),
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events),
            Participant("membership", LakonaNodeLifecycleStage.Membership, events));

        await lifecycle.StartAsync(TestContext.Current.CancellationToken);
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                "start:components", "start:rpc", "start:membership",
                "start:actor-directory", "start:actor-activations", "start:startup-actors",
                "start:membership-stopping",
                "stop:membership-stopping", "stop:startup-actors",
                "stop:actor-activations", "stop:actor-directory",
                "stop:membership", "stop:rpc", "stop:components"
            ],
            events);
    }

    [Theory]
    [InlineData((int)LakonaNodeLifecycleStage.Hotfix)]
    [InlineData((int)LakonaNodeLifecycleStage.ClusterTransport)]
    [InlineData((int)LakonaNodeLifecycleStage.Membership)]
    [InlineData((int)LakonaNodeLifecycleStage.ActorDirectory)]
    [InlineData((int)LakonaNodeLifecycleStage.ActorActivations)]
    [InlineData((int)LakonaNodeLifecycleStage.StartupActors)]
    [InlineData((int)LakonaNodeLifecycleStage.MembershipStopping)]
    public async Task Start_failure_at_each_stage_starts_no_later_stage_and_stops_every_entered_stage(
        int failedStageValue)
    {
        var failedStage = (LakonaNodeLifecycleStage)failedStageValue;
        var events = new List<string>();
        var failure = new InvalidOperationException($"{failedStage} failed");
        var stages = AllStages();
        var lifecycle = Create(stages
            .Select(item => Participant(
                item.Name,
                item.Stage,
                events,
                startFailure: item.Stage == failedStage ? failure : null))
            .ToArray());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
        var entered = stages.TakeWhile(item => item.Stage <= failedStage).ToArray();
        Assert.Equal(
            entered.Select(static item => $"start:{item.Name}")
                .Concat(entered.Reverse().Select(static item => $"stop:{item.Name}")),
            events);
    }

    [Fact]
    public async Task Failed_start_stops_the_failing_participant_and_prior_participants_and_preserves_failure()
    {
        var events = new List<string>();
        var failure = new InvalidOperationException("membership failed");
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events),
            Participant("membership", LakonaNodeLifecycleStage.Membership, events, failure),
            Participant("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping, events));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
        Assert.Equal(
            [
                "start:components", "start:membership",
                "stop:membership", "stop:components"
            ],
            events);
    }

    [Fact]
    public async Task Failed_start_preserves_the_start_failure_when_rollback_also_fails_and_cannot_retry()
    {
        var events = new List<string>();
        var startFailure = new InvalidOperationException("membership start failed");
        var stopFailure = new ArgumentException("membership rollback failed");
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events),
            Participant(
                "membership",
                LakonaNodeLifecycleStage.Membership,
                events,
                startFailure: startFailure,
                stopFailure: stopFailure));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Same(startFailure, exception);
        Assert.Equal(
            ["start:components", "start:membership", "stop:membership", "stop:components"],
            events);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, events.Count);
    }

    [Fact]
    public async Task Canceled_stop_still_attempts_every_started_participant_in_reverse_order()
    {
        var events = new List<string>();
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events, stopOnCancellation: true),
            Participant("membership", LakonaNodeLifecycleStage.Membership, events, stopOnCancellation: true),
            Participant("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping, events, stopOnCancellation: true));
        await lifecycle.StartAsync(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lifecycle.StopAsync(cancellation.Token));

        Assert.Equal(
            [
                "start:components", "start:membership", "start:membership-stopping",
                "stop:membership-stopping", "stop:membership", "stop:components"
            ],
            events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failing_error_logger_cannot_interrupt_reverse_cleanup_or_change_the_primary_error(
        bool rollback)
    {
        var token = TestContext.Current.CancellationToken;
        var events = new List<string>();
        var logger = new ThrowingLogger<LakonaNodeLifecycle>(LogLevel.Error);
        var startup = new InvalidOperationException("start failed");
        var membership = new IOException("membership cleanup failed");
        var components = new IOException("component cleanup failed");
        var lifecycle = new LakonaNodeLifecycle(
            [
                Participant("components", LakonaNodeLifecycleStage.Hotfix, events, stopFailure: components),
                Participant("rpc", LakonaNodeLifecycleStage.ClusterTransport, events),
                Participant("membership", LakonaNodeLifecycleStage.Membership, events,
                    startFailure: rollback ? startup : null, stopFailure: membership)
            ],
            logger,
            Options.Create(new HostOptions()));

        if (rollback)
            Assert.Same(startup, await Record.ExceptionAsync(() => lifecycle.StartAsync(token)));
        else
        {
            await lifecycle.StartAsync(token);
            var error = await Assert.ThrowsAsync<AggregateException>(() => lifecycle.StopAsync(token));
            Assert.Equal([membership, components], error.InnerExceptions);
        }

        await lifecycle.StopAsync(token);
        Assert.Equal(2, logger.Attempts);
        Assert.Equal(
            [
                "start:components", "start:rpc", "start:membership",
                "stop:membership", "stop:rpc", "stop:components"
            ],
            events);
    }

    [Fact]
    public async Task Stop_reports_every_failure_after_attempting_every_started_participant()
    {
        var events = new List<string>();
        var moduleFailure = new InvalidOperationException("module stop failed");
        var membershipStoppingFailure = new ArgumentException("membership-stopping stop failed");
        var lifecycle = Create(
            Participant(
                "components",
                LakonaNodeLifecycleStage.Hotfix,
                events,
                stopFailure: moduleFailure),
            Participant("membership", LakonaNodeLifecycleStage.Membership, events),
            Participant(
                "membership-stopping",
                LakonaNodeLifecycleStage.MembershipStopping,
                events,
                stopFailure: membershipStoppingFailure));
        await lifecycle.StartAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            lifecycle.StopAsync(TestContext.Current.CancellationToken));

        Assert.Equal([membershipStoppingFailure, moduleFailure], exception.InnerExceptions);
        Assert.Equal(
            [
                "start:components", "start:membership", "start:membership-stopping",
                "stop:membership-stopping", "stop:membership", "stop:components"
            ],
            events);
    }

    [Fact]
    public async Task Stop_is_idempotent_after_cleanup_failure()
    {
        var events = new List<string>();
        var lifecycle = Create(
            Participant(
                "components",
                LakonaNodeLifecycleStage.Hotfix,
                events,
                stopFailure: new InvalidOperationException("stop failed")));
        await lifecycle.StartAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<AggregateException>(() =>
            lifecycle.StopAsync(TestContext.Current.CancellationToken));
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["start:components", "stop:components"], events);
    }

    [Theory]
    [InlineData((int)LakonaNodeLifecycleStage.Hotfix)]
    [InlineData((int)LakonaNodeLifecycleStage.ClusterTransport)]
    [InlineData((int)LakonaNodeLifecycleStage.Membership)]
    [InlineData((int)LakonaNodeLifecycleStage.ActorDirectory)]
    [InlineData((int)LakonaNodeLifecycleStage.StartupActors)]
    public async Task Stop_failure_at_each_stage_does_not_skip_any_other_stage(
        int failedStageValue)
    {
        var failedStage = (LakonaNodeLifecycleStage)failedStageValue;
        var events = new List<string>();
        var failure = new InvalidOperationException($"{failedStage} failed");
        var stages = AllStages();
        var lifecycle = Create(stages
            .Select(item => Participant(
                item.Name,
                item.Stage,
                events,
                stopFailure: item.Stage == failedStage ? failure : null))
            .ToArray());
        await lifecycle.StartAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            lifecycle.StopAsync(TestContext.Current.CancellationToken));

        Assert.Equal([failure], exception.InnerExceptions);
        Assert.Equal(
            stages.Select(static item => $"start:{item.Name}")
                .Concat(stages.Reverse().Select(static item => $"stop:{item.Name}")),
            events);
    }

    [Fact]
    public async Task Start_can_only_be_called_once()
    {
        var events = new List<string>();
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events));
        await lifecycle.StartAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("already started", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["start:components"], events);
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Stop_before_start_permanently_closes_the_single_use_lifecycle()
    {
        var events = new List<string>();
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events));
        await lifecycle.StopAsync(TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            lifecycle.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains("stopped", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(events);
    }

    [Fact]
    public void Duplicate_stage_is_rejected_instead_of_creating_registration_order_dependencies()
    {
        var events = new List<string>();

        var exception = Assert.Throws<InvalidOperationException>(() => Create(
            Participant("membership-a", LakonaNodeLifecycleStage.Membership, events),
            Participant("membership-b", LakonaNodeLifecycleStage.Membership, events)));

        Assert.Contains(nameof(LakonaNodeLifecycleStage.Membership), exception.Message, StringComparison.Ordinal);
        Assert.Contains("membership-a", exception.Message, StringComparison.Ordinal);
        Assert.Contains("membership-b", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_cancellation_rolls_back_the_canceled_participant_and_prior_participants()
    {
        var events = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var lifecycle = Create(
            Participant("components", LakonaNodeLifecycleStage.Hotfix, events),
            new DelegateParticipant(
                "membership",
                LakonaNodeLifecycleStage.Membership,
                async token =>
                {
                    events.Add("start:membership");
                    entered.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                },
                _ =>
                {
                    events.Add("stop:membership");
                    return Task.CompletedTask;
                }));

        var start = lifecycle.StartAsync(cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.Equal(
            ["start:components", "start:membership", "stop:membership", "stop:components"],
            events);
    }

    [Fact]
    public async Task Stop_waits_for_in_progress_start_before_cleaning_up()
    {
        var events = new List<string>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifecycle = Create(
            new DelegateParticipant(
                "components",
                LakonaNodeLifecycleStage.Hotfix,
                async _ =>
                {
                    events.Add("start:components");
                    entered.SetResult();
                    await release.Task;
                },
                _ =>
                {
                    events.Add("stop:components");
                    return Task.CompletedTask;
                }));

        var start = lifecycle.StartAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var stop = lifecycle.StopAsync(TestContext.Current.CancellationToken);
        Assert.False(stop.IsCompleted);

        release.SetResult();
        await start;
        await stop;

        Assert.Equal(["start:components", "stop:components"], events);
    }

    [Fact]
    public async Task Host_bridge_uses_the_same_lifecycle_rollback_when_startup_fails()
    {
        var events = new List<string>();
        var failure = new InvalidOperationException("membership failed");
        using var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(static logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton<ILakonaNodeLifecycleParticipant>(
                    Participant("components", LakonaNodeLifecycleStage.Hotfix, events));
                services.AddSingleton<ILakonaNodeLifecycleParticipant>(
                    Participant(
                        "membership",
                        LakonaNodeLifecycleStage.Membership,
                        events,
                        startFailure: failure));
                services.AddSingleton<ILakonaNodeLifecycleParticipant>(
                    Participant("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping, events));
                services.AddSingleton<LakonaNodeLifecycle>();
                services.AddSingleton<IHostedService, LakonaNodeHostedService>();
            })
            .Build();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Same(failure, exception);
        Assert.Equal(
            ["start:components", "start:membership", "stop:membership", "stop:components"],
            events);
    }

    private static (string Name, LakonaNodeLifecycleStage Stage)[] AllStages() =>
    [
        ("components", LakonaNodeLifecycleStage.Hotfix),
        ("rpc", LakonaNodeLifecycleStage.ClusterTransport),
        ("membership", LakonaNodeLifecycleStage.Membership),
        ("actor-directory", LakonaNodeLifecycleStage.ActorDirectory),
        ("actor-activations", LakonaNodeLifecycleStage.ActorActivations),
        ("startup-actors", LakonaNodeLifecycleStage.StartupActors),
        ("membership-stopping", LakonaNodeLifecycleStage.MembershipStopping)
    ];

    private static LakonaNodeLifecycle Create(params ILakonaNodeLifecycleParticipant[] participants) =>
        new(participants, NullLogger<LakonaNodeLifecycle>.Instance, Options.Create(new HostOptions()));

    private static ILakonaNodeLifecycleParticipant Participant(
        string name,
        LakonaNodeLifecycleStage stage,
        List<string> events,
        Exception? startFailure = null,
        Exception? stopFailure = null,
        bool stopOnCancellation = false) =>
        new RecordingParticipant(name, stage, events, startFailure, stopFailure, stopOnCancellation);

    private sealed class RecordingParticipant(
        string name,
        LakonaNodeLifecycleStage stage,
        List<string> events,
        Exception? startFailure,
        Exception? stopFailure,
        bool stopOnCancellation) : ILakonaNodeLifecycleParticipant
    {
        public string Name => name;
        public LakonaNodeLifecycleStage Stage => stage;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            events.Add($"start:{name}");
            return startFailure is null ? Task.CompletedTask : Task.FromException(startFailure);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            events.Add($"stop:{name}");
            if (stopOnCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            return stopFailure is null ? Task.CompletedTask : Task.FromException(stopFailure);
        }
    }

    private sealed class DelegateParticipant(
        string name,
        LakonaNodeLifecycleStage stage,
        Func<CancellationToken, Task> start,
        Func<CancellationToken, Task> stop) : ILakonaNodeLifecycleParticipant
    {
        public string Name => name;
        public LakonaNodeLifecycleStage Stage => stage;
        public Task StartAsync(CancellationToken cancellationToken) => start(cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => stop(cancellationToken);
    }
}
