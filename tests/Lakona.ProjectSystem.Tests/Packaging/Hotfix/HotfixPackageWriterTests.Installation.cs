using Lakona.ProjectSystem.Packaging.Hotfix;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Packaging.Hotfix;

public sealed partial class HotfixPackageWriterTests
{
    private const string InstallVersion = "20260612-153045Z";

    [Fact]
    public async Task Concurrent_installers_only_report_complete_and_repeatable_publications()
    {
        var root = CreateTempRoot();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            await File.WriteAllBytesAsync(Path.Combine(source, "Work.dll"), new byte[4 * 1024 * 1024], token);
            await File.WriteAllTextAsync(Path.Combine(source, "Work.deps.json"), "{}", token);
            var zip = await new HotfixPackageWriter().WritePackageAsync(source, Path.Combine(root, "packages"),
                "Work", "net10.0", "test", InstallVersion, DateTimeOffset.UtcNow, token);
            var installRoot = Path.Combine(root, "install");
            var target = Path.Combine(installRoot, "versions", InstallVersion);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task InstallAsync()
            {
                await start.Task.WaitAsync(token);
                Assert.Equal(InstallVersion, await new HotfixPackageInstaller().InstallAsync(zip, installRoot, token));
                Assert.True(File.Exists(Path.Combine(target, "READY")));
                await HotfixPackageVerifier.VerifyChecksumsAsync(target, "Work.dll", true, token);
            }

            var attempts = Enumerable.Range(0, 4).Select(_ => InstallAsync()).ToArray();
            start.SetResult();
            await Task.WhenAll(attempts);
            await InstallAsync();
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(installRoot, "staging")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Prepared_installs_are_private_and_losers_never_own_the_final_tree()
    {
        var root = CreateTempRoot();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var zip = await WritePackageWithVersionAsync(root, InstallVersion);
            var otherSource = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            await File.WriteAllTextAsync(Path.Combine(otherSource, "Server.Hotfix.dll"), "other", token);
            var other = await new HotfixPackageWriter().WritePackageAsync(otherSource, Path.Combine(root, "other-packages"),
                "Server.Hotfix", "net10.0", "tag", InstallVersion, DateTimeOffset.UtcNow, token);
            var installRoot = Path.Combine(root, "install");
            var staging = Path.Combine(installRoot, "staging");
            var target = Path.Combine(installRoot, "versions", InstallVersion);

            using (var winner = await HotfixPackageInstaller.PrepareAsync(zip, installRoot, token))
            using (var same = await HotfixPackageInstaller.PrepareAsync(zip, installRoot, token))
            using (var conflict = await HotfixPackageInstaller.PrepareAsync(other, installRoot, token))
            {
                using (var canceled = await HotfixPackageInstaller.PrepareAsync(zip, installRoot, token))
                {
                    var prepared = Directory.GetDirectories(staging);
                    Assert.Equal(4, prepared.Length);
                    foreach (var path in prepared)
                    {
                        Assert.True(File.Exists(Path.Combine(path, "READY")));
                        await HotfixPackageVerifier.VerifyChecksumsAsync(path, "Server.Hotfix.dll", true, token);
                    }
                    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cancel.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.PublishAsync(cancel.Token));
                }
                Assert.Equal(3, Directory.GetDirectories(staging).Length);
                Assert.False(Directory.Exists(target));
                Assert.Equal(InstallVersion, await winner.PublishAsync(token));
                Assert.True(File.Exists(Path.Combine(target, "READY")));
                Assert.Equal(2, Directory.GetDirectories(staging).Length);
                await HotfixPackageVerifier.VerifyChecksumsAsync(target, "Server.Hotfix.dll", true, token);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => conflict.PublishAsync(token));
                Assert.Contains("different content", failure.Message);
                Assert.Equal(InstallVersion, await same.PublishAsync(token));
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
            Assert.Equal("dll", await File.ReadAllTextAsync(Path.Combine(target, "Server.Hotfix.dll"), token));
            await HotfixPackageVerifier.VerifyChecksumsAsync(target, "Server.Hotfix.dll", true, token);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
