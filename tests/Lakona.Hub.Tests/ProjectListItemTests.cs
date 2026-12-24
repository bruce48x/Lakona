using Lakona.Hub.Applications;
using Lakona.ProjectSystem;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class ProjectListItemTests
{
    [Fact]
    public void LastOpened_FormatsPersistedTimestampRelativeToCurrentTime()
    {
        var inspection = new LakonaProjectInspection(
            Path.GetTempPath(),
            "SavedProject",
            LakonaProjectStatus.Ready,
            LakonaProjectClient.Console,
            null,
            "1.0.0",
            []);
        var now = new DateTimeOffset(2026, 7, 17, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);

        var neverOpened = ProjectListItem.FromInspection(
            inspection,
            [],
            new HubLocalization(HubLanguage.SimplifiedChinese),
            lastOpenedAtUtc: null,
            timeProvider: clock);
        var openedFiveMinutesAgo = ProjectListItem.FromInspection(
            inspection,
            [],
            new HubLocalization(HubLanguage.English),
            lastOpenedAtUtc: now.AddMinutes(-5),
            timeProvider: clock);

        Assert.Equal("尚未打开", neverOpened.LastOpened);
        Assert.Equal("5 minutes ago", openedFiveMinutesAgo.LastOpened);
    }

    [Fact]
    public void ConsoleClient_FollowsGlobalServerEditorSelection()
    {
        var rider = Application(LocalApplicationKind.Rider, "Rider");
        var visualStudio = Application(LocalApplicationKind.VisualStudio, "Visual Studio");
        var inspection = new LakonaProjectInspection(
            Path.GetTempPath(),
            "Console game",
            LakonaProjectStatus.Ready,
            LakonaProjectClient.Console,
            null,
            "1.0.0",
            []);

        var item = ProjectListItem.FromInspection(
            inspection,
            [visualStudio, rider],
            new HubLocalization(HubLanguage.SimplifiedChinese),
            rider);

        Assert.True(item.CanOpenServer);
        Assert.Same(rider, item.ClientApplication);

        item.UpdateServerEditor(visualStudio);

        Assert.Same(visualStudio, item.ClientApplication);
    }

    [Fact]
    public void ManualLanguageSwitch_UpdatesProjectActionsAndStatus()
    {
        var localization = new HubLocalization(HubLanguage.SimplifiedChinese);
        var rider = Application(LocalApplicationKind.Rider, "Rider");
        var inspection = new LakonaProjectInspection(
            Path.GetTempPath(),
            "",
            LakonaProjectStatus.Ready,
            LakonaProjectClient.Console,
            null,
            null,
            []);
        var item = ProjectListItem.FromInspection(inspection, [rider], localization);

        Assert.Equal("未命名项目", item.Name);
        Assert.Equal("项目结构完整", item.StatusText);
        Assert.Equal("打开", item.OpenText);

        localization.SetLanguage(HubLanguage.English);

        Assert.Equal("Unnamed project", item.Name);
        Assert.Equal("Project structure is complete", item.StatusText);
        Assert.Equal("Open", item.OpenText);
    }

    [Fact]
    public void Dispose_StopsObservingLocalizationChanges()
    {
        var localization = new HubLocalization(HubLanguage.SimplifiedChinese);
        var inspection = new LakonaProjectInspection(
            Path.GetTempPath(),
            "Disposable project",
            LakonaProjectStatus.Ready,
            LakonaProjectClient.Console,
            null,
            "1.0.0",
            []);
        var item = ProjectListItem.FromInspection(inspection, [], localization);
        var notifications = 0;
        item.PropertyChanged += (_, _) => notifications++;

        item.Dispose();
        localization.SetLanguage(HubLanguage.English);

        Assert.Equal(0, notifications);
    }

    [Fact]
    public void TuanjieClient_SelectsTheMatchingTuanjieEditorVersion()
    {
        var older = new LocalApplicationInstallation(
            LocalApplicationKind.Tuanjie,
            "Tuanjie",
            Path.Combine(Path.GetTempPath(), "2022.3.61t9", "Tuanjie.exe"),
            "1.6.8");
        var matching = new LocalApplicationInstallation(
            LocalApplicationKind.Tuanjie,
            "Tuanjie",
            Path.Combine(Path.GetTempPath(), "2022.3.61t8", "Tuanjie.exe"),
            "1.6.7");
        var inspection = new LakonaProjectInspection(
            Path.GetTempPath(),
            "Tuanjie game",
            LakonaProjectStatus.Ready,
            LakonaProjectClient.Tuanjie,
            "1.6.7",
            "1.0.0",
            []);

        var item = ProjectListItem.FromInspection(
            inspection,
            [older, matching],
            new HubLocalization(HubLanguage.SimplifiedChinese));

        Assert.Same(matching, item.ClientApplication);
    }

    [Fact]
    public void MultiClient_ResolvesEachEditorIndependentlyEvenWhenPrimaryHasNoEditor()
    {
        var unity = new LocalApplicationInstallation(LocalApplicationKind.Unity, "Unity", "unity", "6000.3.28f1");
        var code = Application(LocalApplicationKind.VisualStudioCode, "Code");
        var inspection = new LakonaProjectInspection(Path.GetTempPath(), "Demo", LakonaProjectStatus.Ready,
            LakonaProjectClient.Web, null, null, [])
        {
            Clients =
            [
                new("Client", LakonaProjectClient.Web, null, []),
                new("UnityProject", LakonaProjectClient.Unity, "6000.3.28f1", [])
            ]
        };
        using var item = ProjectListItem.FromInspection(inspection, [unity]);
        Assert.True(item.CanOpenClient);
        Assert.Null(item.ClientApplication);
        Assert.Same(unity, item.ResolveApplication(LakonaProjectClient.Unity, "6000.3.28f1"));
        item.UpdateServerEditor(code);
        Assert.Same(code, item.ResolveApplication(LakonaProjectClient.Web, null));
        Assert.Contains("UnityProject", item.ClientOpenToolTip);
        Assert.Contains("Web", item.Client);
    }

    private static LocalApplicationInstallation Application(LocalApplicationKind kind, string name) =>
        new(kind, name, Path.Combine(Path.GetTempPath(), name + ".exe"));

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
