using FrameworkBenchmark.Contracts;
using FrameworkBenchmark.Coordinator;
using Xunit;

namespace FrameworkBenchmark.Tests;

public sealed class ReportEvidenceTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("baseline-failed")]
    [InlineData("candidate-failed")]
    [InlineData("drift")]
    public void ReportsBothCasesButOnlyComparesValidMatchedEvidence(string scenario)
    {
        var baseline = SuiteExpander.Expand(SuiteExpanderTests.CreateSuite()).Single();
        var result = CaseResultValidatorTests.CreateResult(baseline);
        var candidate = baseline with { Id = "direct", Workload = "cluster.direct" };
        var metadata = new Dictionary<string, string>(result.Metadata);
        if (scenario == "drift") metadata["runtime"] = "different-runtime";
        var sample = result with { CaseId = candidate.Id, Workload = candidate.Workload, Metadata = metadata };
        var cases = new List<ValidatedCaseResult>();
        if (scenario != "missing") cases.Add(new(baseline, result, scenario != "baseline-failed", []));
        cases.Add(new(candidate, sample, scenario != "candidate-failed", []));
        var summary = new RunSummary("1", "test", "suite", "local", "native", default, default,
            cases, new Dictionary<string, string>());
        var path = Path.GetTempFileName();
        try
        {
            BenchmarkReportWriter.Write(path, summary);
            var report = File.ReadAllText(path);
            var line = Assert.Single(report.Split('\n'), s => s.StartsWith("| cluster.direct |", StringComparison.Ordinal));
            Assert.Equal(scenario == "valid", line.Contains("1.00x", StringComparison.Ordinal));
            Assert.Contains("Canceled at drain", report, StringComparison.Ordinal);
            if (scenario == "drift") Assert.Contains("different-runtime", report, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
