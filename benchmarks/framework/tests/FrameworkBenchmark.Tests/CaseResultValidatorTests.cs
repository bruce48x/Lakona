using FrameworkBenchmark.Contracts;
using FrameworkBenchmark.Coordinator;
using Xunit;

namespace FrameworkBenchmark.Tests;

public sealed class CaseResultValidatorTests
{
    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(4, 999999, false)]
    [InlineData(1, 1000.0 / 3, true)]
    public void ThroughputRequiresActualSuccessesAndAgreesWithPlannedDuration(int count, double rate, bool valid)
    {
        var original = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();
        var benchmarkCase = original with { Timing = original.Timing with { MeasurementMilliseconds = 3 } };
        var sample = CreateResult(benchmarkCase);
        var result = sample with
        {
            Outcomes = new CaseOutcomeCounts(count, count, count, 0, 0, 0, 0, 0, 0, 0),
            AchievedRequestsPerSecond = rate,
            Histogram = sample.Histogram with
            {
                TotalCount = count, Maximum = count == 0 ? 0 : 100,
                Buckets = count == 0 ? [] : [new HistogramBucket(100, count)]
            }
        };
        Assert.Equal(valid, CaseResultValidator.Validate(benchmarkCase, result).IsValid);
    }

    [Fact]
    public void MetadataRequiresNonblankKeysAndDriverFacts()
    {
        var benchmarkCase = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();
        var result = CreateResult(benchmarkCase);
        foreach (var field in new[] { "runtime", "transport", "serializer", " " })
        {
            var metadata = new Dictionary<string, string>(result.Metadata) { [field] = " " };
            Assert.False(CaseResultValidator.Validate(benchmarkCase, result with { Metadata = metadata }).IsValid);
        }
    }

    [Fact]
    public void Validate_AcceptsCompleteCorrectResult()
    {
        var benchmarkCase = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();

        var validated = CaseResultValidator.Validate(benchmarkCase, CreateResult(benchmarkCase));

        Assert.True(validated.IsValid);
        Assert.Empty(validated.Errors);
    }

    [Fact]
    public void Validate_RejectsCorruptionAndCountMismatch()
    {
        var benchmarkCase = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();
        var result = CreateResult(benchmarkCase) with
        {
            Outcomes = new CaseOutcomeCounts(4, 4, 3, 0, 1, 0, 0, 0, 0, 0),
            Histogram = CreateResult(benchmarkCase).Histogram with { TotalCount = 3 }
        };

        var validated = CaseResultValidator.Validate(benchmarkCase, result);

        Assert.False(validated.IsValid);
        Assert.Contains(validated.Errors, static error => error.Contains("correctness threshold", StringComparison.Ordinal));
        Assert.Contains(validated.Errors, static error => error.Contains("histogram totalCount", StringComparison.Ordinal));
    }

    internal static CaseResult CreateResult(BenchmarkCase benchmarkCase)
    {
        return new CaseResult(
            BenchmarkSchemaVersions.V1,
            benchmarkCase.Id,
            benchmarkCase.Framework,
            benchmarkCase.Workload,
            4000,
            new CaseOutcomeCounts(4, 4, 4, 0, 0, 0, 0, 0, 0, 0),
            new LatencyHistogram("microseconds", 1, 60000000, 3, 4, 100, [new HistogramBucket(100, 4)]),
            new Dictionary<string, string> { ["runtime"] = "fixture", ["transport"] = "fixture", ["serializer"] = "json" });
    }
}
