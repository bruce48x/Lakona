using Lakona.ProjectSystem.Packaging;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Packaging;

public sealed class PackageArchiveTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchivePublicationHonorsCancellationAndCompetingFiles(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(root.FullName, "sample.zip");
            using var stop = new CancellationTokenSource();
            Task Publish() => PackageArchive.PublishAsync(target, async (path, token) =>
            {
                await File.WriteAllTextAsync(path, "ready", token);
                if (cancel) await stop.CancelAsync();
                else await File.WriteAllTextAsync(target, "other", token);
            }, stop.Token);
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Publish);
                Assert.Empty(root.GetFiles());
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(Publish);
                Assert.Equal("other", File.ReadAllText(Assert.Single(root.GetFiles()).FullName));
            }
        }
        finally { root.Delete(true); }
    }
}
