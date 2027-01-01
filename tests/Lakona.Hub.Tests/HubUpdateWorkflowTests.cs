using Lakona.Hub.Updates;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class HubUpdateWorkflowTests
{
    [Fact]
    public async Task ReturningWithinOneHourDoesNotCheckAgain()
    {
        var service = new RecordingUpdateService();
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 8, 2, 8, 0, 0, TimeSpan.Zero));
        using var workflow = Workflow(service, timeProvider: timeProvider);

        await workflow.StartAsync(TestContext.Current.CancellationToken);
        timeProvider.Advance(TimeSpan.FromMinutes(59));
        workflow.Deactivate();
        await workflow.ActivateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, service.CheckCount);
    }

    [Fact]
    public async Task ReturningAfterOneHourChecksAgain()
    {
        var service = new RecordingUpdateService();
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 8, 2, 8, 0, 0, TimeSpan.Zero));
        using var workflow = Workflow(service, timeProvider: timeProvider);

        await workflow.StartAsync(TestContext.Current.CancellationToken);
        timeProvider.Advance(TimeSpan.FromHours(1));
        workflow.Deactivate();
        await workflow.ActivateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, service.CheckCount);
    }

    [Fact]
    public async Task ReturningDuringCheckDoesNotQueueAnotherCheck()
    {
        var service = new PausingUpdateService();
        using var workflow = Workflow(service);

        var startupCheck = workflow.StartAsync(TestContext.Current.CancellationToken);
        await service.FirstCheckStarted.Task;
        workflow.Deactivate();
        var returnCheck = workflow.ActivateAsync(TestContext.Current.CancellationToken);
        service.CompleteFirstCheck();
        await Task.WhenAll(startupCheck, returnCheck);

        Assert.Equal(1, service.CheckCount);
    }

    [Fact]
    public async Task RestoredRecentCheckSkipsStartupAndKeepsAvailableUpdate()
    {
        var service = new RecordingUpdateService();
        var now = new DateTimeOffset(2026, 8, 2, 8, 0, 0, TimeSpan.Zero);
        var restored = Settings(now - TimeSpan.FromMinutes(30));
        using var workflow = Workflow(service, restored, new ManualTimeProvider(now));

        await workflow.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, service.CheckCount);
        Assert.True(workflow.IsUpdateAvailable);
        Assert.Contains("1.1.0", workflow.StatusText, StringComparison.Ordinal);
        Assert.Equal("Download & install", workflow.ActionText);
        Assert.Equal(restored, workflow.Capture());
    }

    [Fact]
    public async Task Migrated_user_installation_rechecks_and_never_hands_off_a_cached_msi()
    {
        var now = DateTimeOffset.UtcNow;
        var expected = new HubAvailableUpdate("1.2.0", "win-x64-user", "hub-v1.2.0",
            new HubReleaseAsset("Lakona.Hub.win-x64-user.zip", new string('b', 64), 456));
        var service = new RecordingUpdateService { CurrentPlatform = expected.Platform, Candidate = expected };
        using var workflow = Workflow(service, Settings(now - TimeSpan.FromMinutes(10)), new ManualTimeProvider(now));

        await workflow.StartAsync(TestContext.Current.CancellationToken);
        await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, service.CheckCount);
        Assert.Equal(expected, service.Launched);
        Assert.Equal(expected.Platform, workflow.Capture()?.Platform);
    }

    [Fact]
    public async Task Changed_installation_after_discovery_requires_a_new_check_before_install()
    {
        var service = new RecordingUpdateService();
        using var workflow = Workflow(service, Settings(DateTimeOffset.UtcNow));
        Assert.True(workflow.IsUpdateAvailable);
        service.CurrentPlatform = "win-x64-user";

        var outcome = await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HubUpdateActionOutcome.Checked, outcome);
        Assert.Equal(1, service.CheckCount);
        Assert.Null(service.Launched);
        Assert.False(workflow.IsUpdateAvailable);
    }

    [Fact]
    public async Task Old_or_mismatched_checks_cannot_suppress_discovery()
    {
        var now = DateTimeOffset.UtcNow;
        var cached = Settings(now);
        foreach (var invalid in new[]
        {
            cached with { InstalledVersion = null },
            cached with { InstalledVersion = "0.9.0" },
            cached with { Platform = "osx-arm64" },
            cached with { CheckedAtUtc = now.AddHours(-1) },
            cached with { CheckedAtUtc = now.AddMinutes(1) },
            cached with { Version = "1.0.0", Tag = "hub-v1.0.0" },
            cached with { Tag = null }
        })
        {
            var service = new RecordingUpdateService();
            using var workflow = Workflow(service, invalid, new ManualTimeProvider(now));
            Assert.Null(workflow.Capture());
            await workflow.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, service.CheckCount);
            Assert.False(workflow.IsUpdateAvailable);
        }
    }

    [Fact]
    public async Task Negative_results_are_fresh_only_for_the_same_installation()
    {
        var service = new RecordingUpdateService();
        var token = TestContext.Current.CancellationToken;
        using var initial = Workflow(service);
        await initial.StartAsync(token);
        var noUpdate = Assert.IsType<HubUpdateCheckSettings>(initial.Capture());
        Assert.Equal(service.CurrentPlatform, noUpdate.Platform);
        Assert.Equal(service.CurrentVersion, noUpdate.InstalledVersion);

        using var restored = Workflow(service, noUpdate);
        await restored.StartAsync(token);
        Assert.Equal(1, service.CheckCount);
        service.CurrentVersion = "1.0.1";
        restored.Deactivate();
        await restored.ActivateAsync(token);
        Assert.Equal(2, service.CheckCount);
    }

    [Fact]
    public async Task ExplicitActionChecksEvenWhenLastCheckIsRecent()
    {
        var service = new RecordingUpdateService();
        using var workflow = Workflow(service);

        await workflow.StartAsync(TestContext.Current.CancellationToken);
        var outcome = await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HubUpdateActionOutcome.Checked, outcome);
        Assert.Equal(2, service.CheckCount);
    }

    [Fact]
    public async Task AvailableUpdateActionOwnsProgressAndReturnsRestartOutcome()
    {
        var service = new RecordingUpdateService
        {
            LaunchResult = HubUpdateLaunchResult.ApplicationRestartInitiated
        };
        using var workflow = Workflow(service, Settings(DateTimeOffset.UtcNow));

        var outcome = await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HubUpdateActionOutcome.ApplicationRestartInitiated, outcome);
        Assert.Equal(1, service.InstallCount);
        Assert.False(workflow.IsProgressVisible);
        Assert.True(workflow.CanExecute);
        Assert.Contains("installed successfully", workflow.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompletedStatusUsesCurrentLanguageInsteadOfCachedDisplayText()
    {
        var service = new RecordingUpdateService
        {
            LaunchResult = HubUpdateLaunchResult.ApplicationRestartInitiated
        };
        var localization = new HubLocalization(HubLanguage.English);
        using var workflow = new HubUpdateWorkflow(
            service,
            localization,
            Settings(DateTimeOffset.UtcNow));

        await workflow.ExecutePrimaryActionAsync(TestContext.Current.CancellationToken);
        var englishStatus = workflow.StatusText;
        localization.SetLanguage(HubLanguage.SimplifiedChinese);

        Assert.NotEqual(englishStatus, workflow.StatusText);
        Assert.Equal(localization.Text.SystemPackageInstalled, workflow.StatusText);
    }

    [Fact]
    public async Task FailedCheckKeepsWorkflowRetryableWithoutPersistingFailure()
    {
        var service = new RecordingUpdateService
        {
            CheckError = new IOException("feed unavailable")
        };
        using var workflow = Workflow(service);
        var persistenceChanges = 0;
        workflow.PersistentStateChanged += (_, _) => persistenceChanges++;

        await workflow.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(workflow.CanExecute);
        Assert.Contains("feed unavailable", workflow.StatusText, StringComparison.Ordinal);
        Assert.Null(workflow.Capture());
        Assert.Equal(0, persistenceChanges);
    }

    private static HubUpdateWorkflow Workflow(
        IHubUpdateService service,
        HubUpdateCheckSettings? restored = null,
        TimeProvider? timeProvider = null) =>
        new(service, new HubLocalization(HubLanguage.English), restored, timeProvider);

    private static HubUpdateCheckSettings Settings(DateTimeOffset checkedAt) => new(
        checkedAt,
        "1.1.0",
        "win-x64",
        "hub-v1.1.0",
        "Lakona.Hub.msi",
        new string('a', 64),
        123,
        "1.0.0");

    private sealed class RecordingUpdateService : IHubUpdateService
    {
        public int CheckCount { get; private set; }

        public int InstallCount { get; private set; }

        public Exception? CheckError { get; init; }

        public HubUpdateLaunchResult LaunchResult { get; init; } = HubUpdateLaunchResult.InstallerOpened;

        public string CurrentVersion { get; set; } = "1.0.0";
        public string CurrentPlatform { get; set; } = "win-x64";
        public HubAvailableUpdate? Candidate { get; init; }
        public HubAvailableUpdate? Launched { get; private set; }

        public Task<HubAvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
        {
            CheckCount++;
            return CheckError is null
                ? Task.FromResult(Candidate)
                : Task.FromException<HubAvailableUpdate?>(CheckError);
        }

        public Task<HubUpdateLaunchResult> PrepareAndLaunchAsync(
            HubAvailableUpdate update,
            IProgress<HubUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            InstallCount++;
            Launched = update;
            progress?.Report(new HubUpdateProgress(
                HubUpdateStage.Downloading,
                update.Asset.Size,
                update.Asset.Size));
            progress?.Report(new HubUpdateProgress(HubUpdateStage.Verifying, 0, 0));
            progress?.Report(new HubUpdateProgress(HubUpdateStage.Installing, 0, 0));
            return Task.FromResult(LaunchResult);
        }
    }

    private sealed class PausingUpdateService : IHubUpdateService
    {
        private readonly TaskCompletionSource firstCheckCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstCheckStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CheckCount { get; private set; }

        public string CurrentVersion => "1.0.0";
        public string CurrentPlatform => "win-x64";

        public async Task<HubAvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
        {
            CheckCount++;
            FirstCheckStarted.TrySetResult();
            await firstCheckCompletion.Task.WaitAsync(cancellationToken);
            return null;
        }

        public void CompleteFirstCheck() => firstCheckCompletion.TrySetResult();

        public Task<HubUpdateLaunchResult> PrepareAndLaunchAsync(
            HubAvailableUpdate update,
            IProgress<HubUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; private set; } = utcNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public void Advance(TimeSpan duration) => UtcNow += duration;
    }
}
