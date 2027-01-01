using System.Globalization;
using System.Text;
using FrameworkBenchmark.Contracts;

namespace FrameworkBenchmark.Coordinator;

public static class BenchmarkReportWriter
{
    public static void Write(string path, RunSummary summary)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Local Framework Benchmark");
        builder.AppendLine();
        builder.AppendLine("> Development evidence only. The load driver and server processes shared one workstation; this is not a publishable network-cluster comparison.");
        builder.AppendLine();
        builder.AppendLine($"- Run: `{summary.RunId}`");
        builder.AppendLine($"- Suite: `{summary.SuiteId}`");
        builder.AppendLine($"- Mode: `{summary.Mode}`");
        foreach (var item in summary.Environment.OrderBy(static item => item.Key, StringComparer.Ordinal))
        {
            builder.Append("- ").Append(item.Key).Append(": `").Append(item.Value).AppendLine("`");
        }

        builder.AppendLine();
        builder.AppendLine("Ratios require valid cases with matching framework, payload, concurrency, timing, histogram settings and adapter metadata.");
        builder.AppendLine("No aggregate score or cross-workload ranking is calculated.");
        builder.AppendLine();
        builder.AppendLine("| Workload | Payload | Concurrency | Framework | Valid | RPS | RPS / echo | p50 us | p50 / echo | p95 us | p99 us | Max us | Errors |");
        builder.AppendLine("| --- | ---: | ---: | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");

        var baselines = summary.Cases
            .Where(static item => item.Case.Workload == "frontdoor.echo")
            .ToDictionary(
                static item => (item.Case.Framework, item.Case.PayloadSize, item.Case.Concurrency));

        foreach (var item in summary.Cases.OrderBy(static item => item.Case.Workload, StringComparer.Ordinal)
                     .ThenBy(static item => item.Case.PayloadSize)
                     .ThenBy(static item => item.Case.Concurrency)
                     .ThenBy(static item => item.Case.Framework, StringComparer.Ordinal))
        {
            baselines.TryGetValue(
                (item.Case.Framework, item.Case.PayloadSize, item.Case.Concurrency),
                out var baseline);
            var comparison = ComparisonError(item, baseline);
            if (comparison is not null) baseline = null;
            var p50 = Percentile(item.Result.Histogram, 0.50);
            var baselineP50 = baseline is null ? 0 : Percentile(baseline.Result.Histogram, 0.50);
            builder.Append("| ").Append(item.Case.Workload)
                .Append(" | ").Append(item.Case.PayloadSize.ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(item.Case.Concurrency.ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(item.Case.Framework)
                .Append(" | ").Append(item.IsValid ? "yes" : "no")
                .Append(" | ").Append(item.Result.AchievedRequestsPerSecond.ToString("F2", CultureInfo.InvariantCulture))
                .Append(" | ").Append(Ratio(item.Result.AchievedRequestsPerSecond, baseline?.Result.AchievedRequestsPerSecond ?? 0))
                .Append(" | ").Append(p50.ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(Ratio(p50, baselineP50))
                .Append(" | ").Append(Percentile(item.Result.Histogram, 0.95).ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(Percentile(item.Result.Histogram, 0.99).ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(item.Result.Histogram.Maximum.ToString(CultureInfo.InvariantCulture))
                .Append(" | ").Append(string.Join(", ", item.Errors.Append(comparison).Where(s => s is not null).DefaultIfEmpty("-")))
                .AppendLine(" |");
        }

        builder.AppendLine();
        builder.AppendLine("## Per-case outcomes");
        builder.AppendLine();
        builder.AppendLine("| Case | Started | Completed | Succeeded | Rejected | Corrupt | Misrouted | Timed out | Disconnected | Canceled at drain | Duplicates | Overflow |");
        builder.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var item in summary.Cases)
        {
            var o = item.Result.Outcomes;
            var duplicates = o.DuplicateResponses?.ToString(CultureInfo.InvariantCulture) ?? "unobservable";
            builder.AppendLine($"| {item.Case.Id} | {o.Started} | {o.Completed} | {o.Succeeded} | {o.Rejected} | {o.Corrupt} | {o.Misrouted} | {o.TimedOut} | {o.Disconnected} | {o.CanceledAtDrain} | {duplicates} | {item.Result.Histogram.OverflowCount} |");
        }
        builder.AppendLine();
        builder.AppendLine("## Adapter metadata");
        foreach (var item in summary.Cases)
        {
            builder.AppendLine();
            builder.Append("### ").AppendLine(item.Case.Id);
            builder.AppendLine();
            foreach (var pair in item.Result.Metadata.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                builder.Append("- ").Append(pair.Key).Append(" `").Append(pair.Value?.Replace("`", "'", StringComparison.Ordinal)).AppendLine("`");
        }
        builder.AppendLine();
        builder.AppendLine("## Rerun");
        builder.AppendLine();
        builder.AppendLine("The same command preserves suite and case identities and creates a new run identity:");
        builder.AppendLine();
        builder.AppendLine("```powershell");
        builder.Append("pwsh -NoProfile -File benchmarks/framework/run.ps1 -Suite ")
            .Append(summary.SuiteId == "framework-v1-smoke" ? "smoke" : "v1");
        var frameworks = summary.Cases.Select(static item => item.Case.Framework).Distinct(StringComparer.Ordinal).ToArray();
        if (frameworks.Length == 1)
        {
            builder.Append(" -Framework ").Append(frameworks[0]);
        }

        var workloads = summary.Cases.Select(static item => item.Case.Workload).Distinct(StringComparer.Ordinal).ToArray();
        if (workloads.Length == 1)
        {
            builder.Append(" -Workload ").Append(workloads[0]);
        }

        builder.AppendLine();
        builder.AppendLine("```");

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, builder.ToString());
    }

    private static string? ComparisonError(ValidatedCaseResult item, ValidatedCaseResult? baseline)
    {
        if (!item.IsValid) return "invalid case";
        if (baseline is null) return "missing echo baseline";
        if (!baseline.IsValid) return "invalid echo baseline";
        if (item.Case.Timing != baseline.Case.Timing || item.Case.Histogram != baseline.Case.Histogram ||
            item.Result.Metadata.Count != baseline.Result.Metadata.Count ||
            item.Result.Metadata.Any(pair => !baseline.Result.Metadata.TryGetValue(pair.Key, out var value) || pair.Value != value))
            return "conditions differ from echo baseline";
        return null;
    }

    private static string Ratio(double value, double baseline) => baseline <= 0
        ? "-"
        : $"{(value / baseline).ToString("F2", CultureInfo.InvariantCulture)}x";

    internal static long Percentile(LatencyHistogram histogram, double percentile)
    {
        if (histogram.TotalCount == 0)
        {
            return 0;
        }

        var target = (long)Math.Ceiling(histogram.TotalCount * percentile);
        long seen = 0;
        foreach (var bucket in histogram.Buckets)
        {
            seen += bucket.Count;
            if (seen >= target)
            {
                return bucket.UpperBound;
            }
        }

        return histogram.Maximum;
    }
}
