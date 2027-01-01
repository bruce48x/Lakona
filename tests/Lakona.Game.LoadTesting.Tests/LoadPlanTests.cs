using Lakona.Game.LoadTesting.Internal;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Lakona.Game.LoadTesting.Tests;

public sealed class LoadPlanTests
{
    [Theory]
    [InlineData(100, 4)]
    [InlineData(30, 3)]
    public async Task SynchronousPrefixesConsumeTheRampBudget(int duration, int expected)
    {
        var clock = new FakeTimeProvider();
        var starts = new List<TimeSpan>();
        var origin = clock.GetTimestamp();
        var scenario = new Scenario((_, _) =>
        {
            starts.Add(clock.GetElapsedTime(origin));
            clock.Advance(TimeSpan.FromMilliseconds(45));
            return ValueTask.CompletedTask;
        });
        var summary = await new LoadRunner(clock).RunAsync(scenario,
            new(4, TimeSpan.FromMilliseconds(90), TimeSpan.FromMilliseconds(duration)),
            TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(expected, summary.StartedUsers);
        Assert.Equal(Enumerable.Range(0, expected).Select(i => TimeSpan.FromMilliseconds(i * 45)), starts);
    }

    [Fact]
    public async Task MultiMonthRunEndsAtTheMonotonicDeadline()
    {
        var clock = new FakeTimeProvider();
        var scenario = new Scenario((user, token) => user.MeasureAsync("hold",
            async ct => await Task.Delay(Timeout.Infinite, ct), token));
        var run = new LoadRunner(clock).RunAsync(scenario, new(1, default, TimeSpan.FromDays(60)),
            TestContext.Current.CancellationToken).AsTask();
        clock.Advance(TimeSpan.FromDays(60));
        var summary = await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, summary.CanceledOperations);
        Assert.Equal(0, summary.FailedOperations);
        Assert.Equal(TimeSpan.FromDays(60), summary.Elapsed);
    }

    private sealed class Scenario(Func<LoadUserContext, CancellationToken, ValueTask> run) : ILoadScenario
    {
        public string Name => "test";
        public ValueTask RunUserAsync(LoadUserContext context, CancellationToken ct) => run(context, ct);
    }

    [Fact]
    public async Task IndependentCancellationIsOneFailure()
    {
        var scenario = new Scenario((user, _) => user.MeasureAsync("login",
            token => ValueTask.FromCanceled(token), new CancellationToken(true)));
        var summary = await new LoadRunner().RunAsync(scenario, new(1, default, TimeSpan.FromMinutes(1)),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, summary.FailedOperations);
        Assert.Equal(0, summary.CanceledOperations);
        Assert.Single(summary.Errors);
        Assert.Empty(summary.Latencies);
    }

    [Fact]
    public void UnsupportedTotalIsRejectedAtConstruction()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new LoadRunOptions(1, TimeSpan.FromDays(1), TimeSpan.MaxValue));
        Assert.Equal("Duration", error.ParamName);
    }

    [Fact]
    public void ErrorSampleDisclosesBothKindsOfMissingEvents()
    {
        var recorder = new LoadRunRecorder("load", 1);
        for (var i = 0; i < 1064; i++)
            recorder.RecordFailedOperation("login", default, new InvalidOperationException(i < 64 ? $"rare{i}" : "late"));
        recorder.RecordFailedOperation("login", default, new InvalidOperationException("rare0"));
        recorder.RecordFailedOperation("send", default, new InvalidOperationException("other"));
        var summary = recorder.CreateSummary(default);
        Assert.Equal(1066, summary.FailedOperations);
        Assert.Equal(6, summary.Errors.Count);
        var text = LoadRunSummaryFormatter.Format(summary);
        Assert.Contains("1000 untracked", text, StringComparison.Ordinal);
        Assert.Contains("59 tracked but omitted", text, StringComparison.Ordinal);
    }
}
