using Lakona.Testing.Compilation;
using Lakona.VersionGuard.PackageVersions;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Lakona.RepositoryGuards.Tests;

public sealed class ValueTaskUsageRepositoryTests
{
    [Fact]
    public void TrackedCSharpUsesPortableValueTaskCompletions()
    {
        var root = RepositoryRoot.Find();
        var files = new GitRepositoryReader(root).TrackedFiles("*.cs");
        Assert.NotEmpty(files);
        var violations = new List<string>();
        foreach (var file in files)
        {
            var path = Path.Combine(root, file);
            if (!File.Exists(path)) continue; // Deleted in the working tree.
            var source = File.ReadAllText(path);
            if (!source.Contains("ValueTask", StringComparison.Ordinal) ||
                (!source.Contains("CompletedTask", StringComparison.Ordinal) &&
                 !source.Contains("FromResult", StringComparison.Ordinal))) continue;
            var syntax = CSharpSyntaxTree.ParseText(source, path: file, cancellationToken: TestContext.Current.CancellationToken);
            violations.AddRange(ValueTaskUsage.Violations(syntax));
        }
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SyntaxCheckDistinguishesCodeFromCommentsStringsAndTask()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            // ValueTask.CompletedTask
            var example = "ValueTask.FromResult(1)";
            var task = Task.FromResult(1);
            var allowed = new ValueTask<int>(1);
            var rejected = global::System.Threading.Tasks.ValueTask . FromResult<int>(2);
            var completed = ValueTask.CompletedTask;
            """, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, ValueTaskUsage.Violations(tree).Count());
    }
}
