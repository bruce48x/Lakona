using System.Text;
using System.Xml.Linq;
using Lakona.Game.Web;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed class ClientFileTransactionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Lakona-Publish-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Stage() => Directory.CreateDirectory(FilePublication.NewStage(root)).FullName;

    [Fact]
    public void PublicationVerifiesWhatWasActuallyReplacedAndRevertsEarlierFiles()
    {
        var a = Path.Combine(root, "a");
        var b = Path.Combine(root, "b");
        File.WriteAllText(a, "first");
        File.WriteAllText(b, "second");
        FileChange[] changes = [new(a, "first"u8.ToArray(), [1]), new(b, "second"u8.ToArray(), [2])];
        Assert.Throws<IOException>(() => FilePublication.Publish(root, Stage(), changes, () =>
        {
            foreach (var file in changes) file.VerifyOriginal();
            File.WriteAllText(b, "edited during publication");
        }, Token));
        Assert.Equal("first", File.ReadAllText(a));
        Assert.Equal("edited during publication", File.ReadAllText(b));
        FilePublication.CheckRecovery(root);
    }

    [Fact]
    public void RollbackKeepsLaterUserSaveAndBackupAndBlocksUncertainRecovery()
    {
        var a = Path.Combine(root, "a");
        File.WriteAllText(a, "prior");
        var stage = Stage();
        var error = Assert.Throws<IOException>(() => FilePublication.Publish(root, stage,
            [new(a, "prior"u8.ToArray(), [1])], () => { }, Token, "destination", () =>
            {
                File.WriteAllText(a, "late save");
                throw new IOException("failure after file publication");
            }));
        Assert.Contains(stage, error.Message);
        Assert.Equal("late save", File.ReadAllText(a));
        Assert.Equal("prior", File.ReadAllText(Path.Combine(stage, "change-0.bak")));
        Assert.Throws<IOException>(() => FilePublication.CheckRecovery(root));
    }

    [Fact]
    public void CommittedDirectoryIsNotReportedAsFailedWhenTheJournalIsLocked()
    {
        if (!OperatingSystem.IsWindows()) return;
        var stage = Stage();
        var journal = Path.Combine(stage, "recover.txt");
        var client = Path.Combine(root, "Client");
        var source = Directory.CreateDirectory(Path.Combine(stage, "Client")).FullName;
        FileStream? hold = null;
        try
        {
            var warning = FilePublication.Publish(root, stage, [], () => { }, Token, client, () =>
            {
                hold = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Directory.Move(source, client);
            });
            Assert.Contains(journal, warning);
            Assert.True(Directory.Exists(client));
            Assert.Contains(client, File.ReadAllText(journal));
            Assert.Equal("COMMITTED", File.ReadLines(journal).Last());
            FilePublication.CheckRecovery(root);
        }
        finally { hold?.Dispose(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ExistingXmlKeepsItsEncodingBomAndLineEndings(int kind)
    {
        Encoding encoding = kind switch { 0 => new UTF8Encoding(false), 1 => Encoding.UTF8, 2 => Encoding.Unicode, _ => Encoding.BigEndianUnicode };
        var path = Path.Combine(root, "App.csproj");
        File.WriteAllText(path, $"<?xml version=\"1.0\" encoding=\"{encoding.WebName}\"?>\r\n<Project>\r\n</Project>", encoding);
        var files = new ClientFileTransaction(root);
        files.Changes[path] = files.Read(path)!.Replace("</Project>", "  <!--设计-->\n</Project>");
        files.Publish(Stage(), Token);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(encoding.GetPreamble(), bytes.Take(encoding.GetPreamble().Length));
        Assert.Contains("设计", XDocument.Load(path).ToString());
        Assert.DoesNotContain("\n", File.ReadAllText(path).Replace("\r\n", ""));
        var next = new ClientFileTransaction(root);
        next.Read(path);
        File.WriteAllText(path, File.ReadAllText(path), kind == 0 ? Encoding.UTF8 : new UTF8Encoding(false));
        Assert.Throws<IOException>(next.Validate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnityCacheAndManifestKeepConcurrentEditsAndCanBeRetried(bool check)
    {
        var client = Directory.CreateDirectory(Path.Combine(root, "Client")).FullName;
        var cache = Directory.CreateDirectory(Path.Combine(client, "Assets", "Packages")).FullName;
        var manifest = Path.Combine(client, "Assets", "packages.config");
        var temporary = Stage();
        var restored = Directory.CreateDirectory(Path.Combine(temporary, "Assets", "Packages")).FullName;
        File.WriteAllText(Path.Combine(cache, "old"), "before");
        File.WriteAllText(Path.Combine(restored, "new"), "after");
        File.WriteAllText(manifest, "<packages/>");
        var update = new LakonaUnityRestorePlan(client);
        var target = check ? "<packages/>" : "<packages><!--updated--></packages>";
        File.WriteAllText(manifest, "<packages/><!--late-->");
        Assert.Throws<IOException>(() => update.Install(target, temporary, check));
        Assert.Equal("<packages/><!--late-->", File.ReadAllText(manifest));
        Assert.True(File.Exists(Path.Combine(cache, "old")));
        Assert.True(File.Exists(Path.Combine(restored, "new")));
        if (check) File.WriteAllText(manifest, target);
        new LakonaUnityRestorePlan(client).Install(target, temporary, check);
        Assert.Equal(target, File.ReadAllText(manifest));
        Assert.True(File.Exists(Path.Combine(cache, "new")));
        Assert.True(File.Exists(Path.Combine(temporary, "previous", "old")));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Theory(Skip = "Windows directory renames honor child file sharing modes.", SkipUnless = nameof(IsWindows))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unity_cache_handoff_retries_only_the_prepared_directory_and_rolls_back_on_timeout(bool release)
    {
        var cache = Directory.CreateDirectory(Path.Combine(root, "Assets", "Packages")).FullName;
        var manifest = Path.Combine(root, "Assets", "packages.config");
        var temporary = Stage();
        var restored = Directory.CreateDirectory(Path.Combine(temporary, "Assets", "Packages")).FullName;
        File.WriteAllText(Path.Combine(cache, "old"), "prior");
        const string before = "<packages/><!--prior-->";
        const string after = "<packages/><!--next-->";
        File.WriteAllText(manifest, before);
        var plan = new LakonaUnityRestorePlan(root);
        using var held = File.Open(Path.Combine(restored, "candidate"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        var publication = Task.Run(() => plan.Install(after, temporary, check: false), Token);
        if (release)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!publication.IsCompleted && !Directory.Exists(Path.Combine(temporary, "previous")))
                await Task.Delay(10, timeout.Token);
            held.Dispose();
            await publication;
            Assert.Equal(after, File.ReadAllText(manifest));
            Assert.True(File.Exists(Path.Combine(cache, "candidate")));
            Assert.Equal("prior", File.ReadAllText(Path.Combine(temporary, "previous", "old")));
        }
        else
        {
            await Assert.ThrowsAnyAsync<IOException>(() => publication);
            Assert.Equal(before, File.ReadAllText(manifest));
            Assert.Equal("prior", File.ReadAllText(Path.Combine(cache, "old")));
            Assert.True(File.Exists(Path.Combine(restored, "candidate")));
        }
    }

    [Fact]
    public void UnityCacheFailureRestoresOriginalManifestAndPackageDirectory()
    {
        var cache = Directory.CreateDirectory(Path.Combine(root, "Assets", "Packages")).FullName;
        var manifest = Path.Combine(root, "Assets", "packages.config");
        File.WriteAllText(manifest, "<packages/>");
        var plan = new LakonaUnityRestorePlan(root);
        Assert.ThrowsAny<IOException>(() => plan.Install("<packages><!--updated--></packages>", Stage(), false));
        Assert.True(Directory.Exists(cache));
        Assert.Equal("<packages/>", File.ReadAllText(manifest));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
