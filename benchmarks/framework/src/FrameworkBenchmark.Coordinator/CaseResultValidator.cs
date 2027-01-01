using FrameworkBenchmark.Contracts;

namespace FrameworkBenchmark.Coordinator;

public static class CaseResultValidator
{
    public static ValidatedCaseResult Validate(BenchmarkCase benchmarkCase, CaseResult result)
    {
        ArgumentNullException.ThrowIfNull(benchmarkCase);
        ArgumentNullException.ThrowIfNull(result);
        var errors = new List<string>();

        Equal(BenchmarkSchemaVersions.V1, result.SchemaVersion, "schemaVersion", errors);
        Equal(benchmarkCase.Id, result.CaseId, "caseId", errors);
        Equal(benchmarkCase.Framework, result.Framework, "framework", errors);
        Equal(benchmarkCase.Workload, result.Workload, "workload", errors);

        if (!double.IsFinite(result.AchievedRequestsPerSecond) || result.AchievedRequestsPerSecond < 0)
        {
            errors.Add("achievedRequestsPerSecond must be finite and non-negative");
        }
        var expectedRate = result.Outcomes.Succeeded * 1000d / benchmarkCase.Timing.MeasurementMilliseconds;
        if (result.Outcomes.Succeeded <= 0)
            errors.Add("at least one successful request is required for comparison");
        if (Math.Abs(expectedRate - result.AchievedRequestsPerSecond) > Math.Abs(expectedRate) * 1e-9)
            errors.Add("achievedRequestsPerSecond disagrees with succeeded and measurementMilliseconds");

        var outcomeValues = new[]
        {
            result.Outcomes.Started,
            result.Outcomes.Completed,
            result.Outcomes.Succeeded,
            result.Outcomes.Rejected,
            result.Outcomes.Corrupt,
            result.Outcomes.Misrouted,
            result.Outcomes.TimedOut,
            result.Outcomes.Disconnected,
            result.Outcomes.CanceledAtDrain,
            result.Outcomes.DuplicateResponses
        };
        if (outcomeValues.Any(static value => value < 0))
        {
            errors.Add("outcome counts must be non-negative");
        }

        var terminal = result.Outcomes.Completed + result.Outcomes.TimedOut +
            result.Outcomes.Disconnected + result.Outcomes.CanceledAtDrain;
        if (result.Outcomes.Started != terminal)
        {
            errors.Add($"started ({result.Outcomes.Started}) does not equal terminal outcomes ({terminal})");
        }

        var completed = result.Outcomes.Succeeded + result.Outcomes.Rejected +
            result.Outcomes.Corrupt + result.Outcomes.Misrouted;
        if (result.Outcomes.Completed != completed)
        {
            errors.Add($"completed ({result.Outcomes.Completed}) does not equal completed outcomes ({completed})");
        }

        if (result.Outcomes.Rejected != 0 || result.Outcomes.Corrupt != 0 ||
            result.Outcomes.Misrouted != 0 || result.Outcomes.TimedOut != 0 ||
            result.Outcomes.Disconnected != 0 || result.Outcomes.CanceledAtDrain != 0 ||
            result.Outcomes.DuplicateResponses is > 0)
        {
            errors.Add("correctness threshold requires every error outcome to be zero");
        }

        ValidateHistogram(benchmarkCase, result, errors);
        if (result.Metadata is null || result.Metadata.Any(pair =>
                string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)) ||
            (result.Outcomes.DuplicateResponses is null && !result.Metadata.ContainsKey("duplicateObservation")) ||
            !new[] { "runtime", "transport", "serializer" }.All(result.Metadata.ContainsKey))
        {
            errors.Add("driver metadata requires runtime, transport, serializer and nonblank keys and values");
        }

        return new ValidatedCaseResult(benchmarkCase, result, errors.Count == 0, errors);
    }

    private static void ValidateHistogram(BenchmarkCase benchmarkCase, CaseResult result, List<string> errors)
    {
        var histogram = result.Histogram;
        Equal(benchmarkCase.Histogram.Unit, histogram.Unit, "histogram.unit", errors);
        if (histogram.LowestDiscernibleValue != benchmarkCase.Histogram.LowestDiscernibleValue ||
            histogram.HighestTrackableValue != benchmarkCase.Histogram.HighestTrackableValue ||
            histogram.SignificantDigits != benchmarkCase.Histogram.SignificantDigits)
        {
            errors.Add("histogram configuration does not match the case command");
            return;
        }

        if (histogram.TotalCount != result.Outcomes.Completed)
        {
            errors.Add($"histogram totalCount ({histogram.TotalCount}) does not equal completed ({result.Outcomes.Completed})");
        }

        if (histogram.OverflowCount != 0 || histogram.Maximum > histogram.HighestTrackableValue)
            errors.Add($"histogram exceeds the configured range (overflowCount {histogram.OverflowCount})");
        if (histogram.TotalCount < 0 || (histogram.TotalCount == 0 ? histogram.Maximum != 0 : histogram.Maximum <= 0))
            errors.Add("histogram maximum is inconsistent with totalCount");

        try
        {
            ValidateBuckets(histogram, errors);
        }
        catch (OverflowException) { errors.Add("histogram exceeds the supported numeric range"); }
    }

    private static void ValidateBuckets(LatencyHistogram histogram, List<string> errors)
    {
        long Round(long value) => HistogramBucketQuantizer.UpperBound(value, histogram.SignificantDigits);
        var first = Round(histogram.LowestDiscernibleValue);
        var last = histogram.TotalCount == 0 ? 0 : Round(Math.Clamp(
            histogram.Maximum, histogram.LowestDiscernibleValue, histogram.HighestTrackableValue));
        long previousBound = 0;
        long bucketTotal = 0;
        foreach (var bucket in histogram.Buckets)
        {
            if (bucket.UpperBound <= previousBound || bucket.Count <= 0 ||
                bucket.UpperBound < first || bucket.UpperBound > last || Round(bucket.UpperBound) != bucket.UpperBound)
            {
                errors.Add("histogram buckets require increasing quantized bounds and positive counts");
                break;
            }

            previousBound = bucket.UpperBound;
            bucketTotal = checked(bucketTotal + bucket.Count);
        }

        if (previousBound != last)
            errors.Add("histogram final bucket does not match the rounded maximum");

        if (bucketTotal != histogram.TotalCount)
        {
            errors.Add($"histogram bucket count ({bucketTotal}) does not equal totalCount ({histogram.TotalCount})");
        }
    }

    private static void Equal(string expected, string actual, string property, List<string> errors)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            errors.Add($"{property} expected '{expected}' but was '{actual}'");
        }
    }
}
