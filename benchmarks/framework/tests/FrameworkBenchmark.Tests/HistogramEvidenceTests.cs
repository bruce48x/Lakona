using FrameworkBenchmark.Contracts;
using FrameworkBenchmark.Coordinator;
using Xunit;

namespace FrameworkBenchmark.Tests;

public sealed class HistogramEvidenceTests
{
    [Theory]
    [InlineData(100, 100, true)]
    [InlineData(1001, 1010, true)]
    [InlineData(7001, 7010, true)]
    [InlineData(7002, 7010, false)]
    [InlineData(1001, 1001, false)]
    [InlineData(7000, 100, false)]
    [InlineData(100, 66000000, false)]
    [InlineData(0, 100, false)]
    public void BucketsMustExplainTheObservedMaximum(long maximum, long upperBound, bool expected)
    {
        var original = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();
        var command = original with { Histogram = original.Histogram with { HighestTrackableValue = 7001 } };
        var sample = CaseResultValidatorTests.CreateResult(command);
        var histogram = sample.Histogram with
        {
            HighestTrackableValue = 7001, Maximum = maximum, Buckets = [new HistogramBucket(upperBound, 4)]
        };
        Assert.Equal(expected, CaseResultValidator.Validate(command, sample with { Histogram = histogram }).IsValid);
    }
}
