using Lakona.ProjectSystem;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class ProjectCreationFailureTests
{
    [Fact]
    public void Draft_has_actionable_context_without_raw_output_or_private_configuration()
    {
        var draft = new HubCreationDraft("PrivateGame", @"D:\private", "unity", "2022.3", "kcp", "memorypack", "openupm", "redis");
        var exception = new LakonaProjectCreationException("""
            Cannot resolve Unity dependencies.
            D:\My Files\PrivateGame\test.csproj : error NU1301: Unable to load index https://user:secret@private.example/index.json?token=abc
            D:\private\PrivateGame\test.csproj
            Authorization: Bearer secret-token
            Server=db;User ID=root;Password=secret
            private process output
            """);
        var report = ProjectCreationFailure.Create(draft, "10.0.400",
            LakonaProjectCreationStage.RestoringClientDependencies, exception, HubText.For(HubLanguage.English));

        Assert.Contains("NU1301", report.Summary);
        Assert.DoesNotContain("private", report.Summary);
        Assert.Contains("private process output", report.Diagnostics);
        Assert.Contains("error NU1301: Unable to load index", report.Diagnostics);
        Assert.DoesNotContain("My Files", report.Diagnostics);
        Assert.StartsWith("https://github.com/bruce48x/Lakona/issues/new?", report.IssueUrl);
        var url = Uri.UnescapeDataString(report.IssueUrl);
        Assert.Contains("title=[Hub] Project creation failed", url);
        Assert.Contains("&body=## Project creation failed", url);
        Assert.DoesNotContain("private process output", url);
        Assert.DoesNotContain("Unable to load index", url);
        foreach (var content in new[] { report.Diagnostics, url })
        {
            Assert.Contains("NU1301", content);
            Assert.Contains("10.0.400", content);
            Assert.Contains("unity 2022.3", content);
            Assert.Contains("redis", content);
            Assert.DoesNotContain("PrivateGame", content);
            Assert.DoesNotContain("private.example", content);
            Assert.DoesNotContain("secret", content);
            Assert.DoesNotContain("root", content);
        }
    }
}
