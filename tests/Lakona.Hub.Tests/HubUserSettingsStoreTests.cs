using Xunit;
using System.Text.Json;
using Lakona.Hub.Applications;

namespace Lakona.Hub.Tests;

public sealed class HubUserSettingsStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(null)]
    [InlineData("0.2.17")]
    public void SaveAndLoad_RestoresLanguageAndImportedProjectsInANewStoreInstance(string? installedVersion)
    {
        var path = Path.Combine(root, "user-settings.json");
        var projectPaths = new[]
        {
            Path.Combine(root, "FirstProject"),
            Path.Combine(root, "SecondProject")
        };

        var checkedAt = new DateTimeOffset(2026, 7, 16, 1, 2, 3, TimeSpan.Zero);
        var addedAt = checkedAt.AddDays(-2);
        var settings = new HubUserSettings(
            HubLanguage.TraditionalChinese,
            HubThemePreference.Light,
            Path.Combine(root, "Rider.exe"),
            [new HubProjectSettings(projectPaths[0], checkedAt, addedAt, "UnityProject"),
             new HubProjectSettings(projectPaths[1], null)],
            [new HubDetectedApplicationSettings("Unity", "Unity 6", Path.Combine(root, "Unity.exe"), "6000.3.3f1"),
             new HubDetectedApplicationSettings("Rider", "Rider", Path.Combine(root, "rider"), "2026.2.4", FlatpakInstallationScope.User)],
            new HubCreationDraft("SavedGame", root, "godot", "4.6", "tcp", "json", "embedded"),
            "Settings",
            new HubWindowSettings(120, 80, 1280, 900, "Maximized"),
            new HubUpdateCheckSettings(checkedAt, "0.2.18", "win-x64", "hub-v0.2.18", "Lakona.msi", "abc", 123, installedVersion));

        new HubUserSettingsStore(path).Save(settings);

        var loaded = new HubUserSettingsStore(path).Load(HubLanguage.English);

        Assert.Equal(HubLanguage.TraditionalChinese, loaded.Language);
        Assert.Equal(HubThemePreference.Light, loaded.Theme);
        Assert.Equal(projectPaths, loaded.Projects.Select(project => project.Path));
        Assert.Equal(settings.SelectedServerEditorPath, loaded.SelectedServerEditorPath);
        Assert.Equal(settings.Projects[0].LastOpenedAtUtc, loaded.Projects[0].LastOpenedAtUtc);
        Assert.Equal(settings.Projects[0].AddedAtUtc, loaded.Projects[0].AddedAtUtc);
        Assert.Equal("UnityProject", loaded.Projects[0].LastClientName);
        Assert.Null(loaded.Projects[1].LastClientName);
        Assert.Equal(settings.DetectedApplications, loaded.DetectedApplications);
        Assert.Equal(settings.CreationDraft, loaded.CreationDraft);
        Assert.Equal(settings.CurrentPage, loaded.CurrentPage);
        Assert.Equal(settings.Window, loaded.Window);
        Assert.Equal(settings.UpdateCheck, loaded.UpdateCheck);
    }

    [Fact]
    public void Load_UsesDetectedLanguageAndNoProjectsBeforeTheFirstSave()
    {
        var loaded = new HubUserSettingsStore(Path.Combine(root, "missing.json"))
            .Load(HubLanguage.SimplifiedChinese);

        Assert.Equal(HubLanguage.SimplifiedChinese, loaded.Language);
        Assert.Equal(HubThemePreference.System, loaded.Theme);
        Assert.Empty(loaded.Projects);
        Assert.Null(loaded.SelectedServerEditorPath);
        Assert.Empty(loaded.DetectedApplications);
        Assert.Null(loaded.CreationDraft);
        Assert.Null(loaded.Window);
        Assert.Null(loaded.UpdateCheck);
    }

    [Fact]
    public void Load_MigratesVersionOneLanguageAndProjectPaths()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "user-settings.json");
        var projectPath = Path.Combine(root, "LegacyProject");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            language = "English",
            projectPaths = new[] { projectPath }
        }));

        var loaded = new HubUserSettingsStore(path).Load(HubLanguage.SimplifiedChinese);

        Assert.Equal(HubLanguage.English, loaded.Language);
        Assert.Equal(HubThemePreference.System, loaded.Theme);
        Assert.Equal(projectPath, Assert.Single(loaded.Projects).Path);
    }

    [Fact]
    public void Load_MigratesTheFirstVersionTwoProjectEditorToTheGlobalSelection()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "user-settings.json");
        var projectPath = Path.Combine(root, "LegacyProject");
        var riderPath = Path.Combine(root, "Rider.exe");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            language = "English",
            projects = new[]
            {
                new { path = projectPath, selectedServerEditorPath = riderPath, lastOpenedAtUtc = (DateTimeOffset?)null }
            }
        }));

        var loaded = new HubUserSettingsStore(path).Load(HubLanguage.SimplifiedChinese);

        Assert.Equal(riderPath, loaded.SelectedServerEditorPath);
        Assert.Equal(HubThemePreference.System, loaded.Theme);
        Assert.Equal(projectPath, Assert.Single(loaded.Projects).Path);
    }

    [Fact]
    public void Load_UsesSystemThemeWhenCurrentPreferenceIsInvalid()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "user-settings.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 5,
            language = "English",
            theme = "Midnight"
        }));

        var loaded = new HubUserSettingsStore(path).Load(HubLanguage.SimplifiedChinese);

        Assert.Equal(HubThemePreference.System, loaded.Theme);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
