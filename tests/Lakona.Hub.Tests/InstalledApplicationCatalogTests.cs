using Lakona.Hub.Applications;
using Xunit;

namespace Lakona.Hub.Tests;

public sealed class InstalledApplicationCatalogTests
{
    [Fact]
    public void Detect_PrefersRiderThenVisualStudioThenVsCodeAndDeduplicatesPaths()
    {
        using var executables = TestExecutables.Create("rider64.exe", "devenv.exe", "Code.exe", "CustomIde.exe");
        var rider = new LocalApplicationInstallation(LocalApplicationKind.Rider, "Rider", executables["rider64.exe"]);
        var visualStudio = new LocalApplicationInstallation(LocalApplicationKind.VisualStudio, "Visual Studio", executables["devenv.exe"]);
        var vsCode = new LocalApplicationInstallation(LocalApplicationKind.VisualStudioCode, "VS Code", executables["Code.exe"]);
        var customIde = new LocalApplicationInstallation(LocalApplicationKind.Other, "Custom IDE", executables["CustomIde.exe"]);
        var source = new FakeProbeSource([customIde, vsCode, rider, visualStudio, rider]);

        var detected = new InstalledApplicationCatalog(source).Detect();
        var editors = InstalledApplicationCatalog.ServerEditors(detected);

        Assert.Equal(["Rider", "Visual Studio", "VS Code", "Custom IDE"], editors.Select(editor => editor.DisplayName));
    }

    [Fact]
    public void Detect_KeepsUnityHubAndEveryUnityEditorInstallation()
    {
        using var executables = TestExecutables.Create("Unity Hub.exe", "Unity-2022.exe", "Unity-6.exe");
        var source = new FakeProbeSource(
        [
            new(LocalApplicationKind.Unity, "Unity", executables["Unity-2022.exe"], "2022.3"),
            new(LocalApplicationKind.UnityHub, "Unity Hub", executables["Unity Hub.exe"], "3.16"),
            new(LocalApplicationKind.Unity, "Unity", executables["Unity-6.exe"], "6000.3")
        ]);

        var detected = new InstalledApplicationCatalog(source).Detect();

        Assert.Equal(
            [LocalApplicationKind.UnityHub, LocalApplicationKind.Unity, LocalApplicationKind.Unity],
            detected.Select(application => application.Kind));
        Assert.Equal(["3.16", "6000.3", "2022.3"], detected.Select(application => application.Version));
    }

    [Fact]
    public void Detect_OrdersTuanjieProductVersionsNumerically()
    {
        using var executables = TestExecutables.Create("Tuanjie-167.exe", "Tuanjie-168.exe", "Tuanjie-1610.exe");
        var source = new FakeProbeSource(
        [
            new(LocalApplicationKind.Tuanjie, "Tuanjie", executables["Tuanjie-167.exe"], "1.6.7"),
            new(LocalApplicationKind.Tuanjie, "Tuanjie", executables["Tuanjie-168.exe"], "1.6.8"),
            new(LocalApplicationKind.Tuanjie, "Tuanjie", executables["Tuanjie-1610.exe"], "1.6.10")
        ]);

        var detected = new InstalledApplicationCatalog(source).Detect();

        Assert.Equal(["1.6.10", "1.6.8", "1.6.7"], detected.Select(application => application.Version));
    }

    [Fact]
    public void TryCreateInstallation_RecognizesTuanjieHubAndEditorVersionLayout()
    {
        var root = Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N"));
        var hub = Path.Combine(root, "Tuanjie Hub", OperatingSystem.IsLinux() ? "tuanjiehub" : "Tuanjie Hub.exe");
        var editor = Path.Combine(root, "Tuanjie", "Hub", "Editor", "2022.3.999t1", "Editor",
            OperatingSystem.IsLinux() ? "Tuanjie" : "Tuanjie.exe");
        try
        {
            TestApplicationExecutable.Create(hub);
            TestApplicationExecutable.Create(editor);

            Assert.True(SystemApplicationProbeSource.TryCreateInstallation(
                LocalApplicationKind.TuanjieHub,
                hub,
                out var hubInstallation));
            Assert.Equal("Tuanjie Hub", hubInstallation.DisplayName);

            Assert.True(SystemApplicationProbeSource.TryCreateInstallation(
                LocalApplicationKind.Tuanjie,
                editor,
                out var editorInstallation));
            Assert.Equal("2022.3.999t1", editorInstallation.Version);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolveTuanjieVersion_UsesHubProductVersionMappingAndFallsBackSafely()
    {
        var root = Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N"));
        var mapping = Path.Combine(root, "versionMapping.json");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(mapping, "{\"2022.3.61t8\":\"1.6.7\"}");

            Assert.Equal("1.6.7", SystemApplicationProbeSource.ResolveTuanjieVersion("2022.3.61t8", mapping));
            Assert.Equal("2022.3.61t99", SystemApplicationProbeSource.ResolveTuanjieVersion("2022.3.61t99", mapping));
            Assert.Equal("2022.3.61t8", SystemApplicationProbeSource.ResolveTuanjieVersion(
                "2022.3.61t8",
                Path.Combine(root, "missing.json")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void Detect_IgnoresMissingAndRelativeExecutables()
    {
        var source = new FakeProbeSource(
        [
            new(LocalApplicationKind.Rider, "Rider", "rider64.exe"),
            new(LocalApplicationKind.Godot, "Godot", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe"))
        ]);

        Assert.Empty(new InstalledApplicationCatalog(source).Detect());
    }

    [Fact]
    public void MergePreferred_PutsManualPathFirstAndKeepsOtherDetectedVersions()
    {
        var automatic = new[]
        {
            new LocalApplicationInstallation(LocalApplicationKind.Unity, "Unity", @"C:\Unity\6000.3\Unity.exe", "6000.3"),
            new LocalApplicationInstallation(LocalApplicationKind.Unity, "Unity", @"C:\Unity\2022.3\Unity.exe", "2022.3")
        };
        var manual = new[]
        {
            new LocalApplicationInstallation(LocalApplicationKind.Unity, "Unity", @"D:\Unity\Unity.exe", "6000.2")
        };

        var merged = InstalledApplicationCatalog.MergePreferred(automatic, manual);

        Assert.Equal(@"D:\Unity\Unity.exe", merged[0].ExecutablePath);
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void TryCreateInstallation_ValidatesExecutableForSelectedKind()
    {
        var riderName = OperatingSystem.IsLinux() ? "rider" : "rider64.exe";
        using var executables = TestExecutables.Create(riderName, "Godot_v4.6.exe");

        Assert.True(SystemApplicationProbeSource.TryCreateInstallation(
            LocalApplicationKind.Rider,
            executables[riderName],
            out var rider));
        Assert.Equal(LocalApplicationKind.Rider, rider.Kind);
        Assert.False(SystemApplicationProbeSource.TryCreateInstallation(
            LocalApplicationKind.Unity,
            executables["Godot_v4.6.exe"],
            out _));
    }

    [Fact]
    public void TryCreateManualInstallation_RecognizesEngineHubsAndAcceptsArbitraryIde()
    {
        var unityHubName = OperatingSystem.IsLinux() ? "unityhub" : "Unity Hub.exe";
        var tuanjieHubName = OperatingSystem.IsLinux() ? "tuanjiehub" : "Tuanjie Hub.exe";
        using var executables = TestExecutables.Create(unityHubName, tuanjieHubName, "CustomIde.exe");

        Assert.True(SystemApplicationProbeSource.TryCreateManualInstallation(
            executables[unityHubName],
            out var unityHub));
        Assert.Equal(LocalApplicationKind.UnityHub, unityHub.Kind);

        Assert.True(SystemApplicationProbeSource.TryCreateManualInstallation(
            executables[tuanjieHubName],
            out var tuanjieHub));
        Assert.Equal(LocalApplicationKind.TuanjieHub, tuanjieHub.Kind);

        Assert.True(SystemApplicationProbeSource.TryCreateManualInstallation(
            executables["CustomIde.exe"],
            out var customIde));
        Assert.Equal(LocalApplicationKind.Other, customIde.Kind);
        Assert.Equal("CustomIde", customIde.DisplayName);
    }

    [Fact]
    public void TryCreateManualInstallation_RecognizesNativeLinuxRiderScript()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var executables = TestExecutables.Create("rider.sh");

        Assert.True(SystemApplicationProbeSource.TryCreateManualInstallation(
            executables["rider.sh"],
            out var rider));
        Assert.Equal(LocalApplicationKind.Rider, rider.Kind);
    }

    [Fact]
    public void TryCreateInstallation_ResolvesMacApplicationBundle()
    {
        var root = Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N"));
        var bundle = Path.Combine(root, "Rider.app");
        var executable = Path.Combine(bundle, "Contents", "MacOS", "rider");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            TestApplicationExecutable.Create(executable);

            Assert.True(SystemApplicationProbeSource.TryCreateInstallation(
                LocalApplicationKind.Rider,
                bundle,
                out var installation));
            Assert.Equal(executable, installation.ExecutablePath);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void WindowsGodotDiscovery_FindsPortableEditorAndHomeWithoutListingConsoleTwice()
    {
        using var files = TestExecutables.Create();
        const string name = "Godot_v4.6.2-stable_mono_win64";
        var portable = Directory.CreateDirectory(files[name]).FullName;
        var home = Directory.CreateDirectory(files["custom"]).FullName;
        var editor = Path.Combine(portable, name + ".exe");
        var versioned = Path.Combine(home, "Godot_v4.5-stable_win64.exe");
        var standard = Path.Combine(home, "Godot.exe");
        TestApplicationExecutable.Create(editor);
        TestApplicationExecutable.Create(Path.Combine(portable, name + "_console.exe"));
        TestApplicationExecutable.Create(versioned);
        TestApplicationExecutable.Create(standard);

        var candidates = new List<(LocalApplicationKind Kind, string Path)>();
        SystemApplicationProbeSource.AddWindowsUserGodotInstallations(candidates, files[""], null);
        Assert.Equal((LocalApplicationKind.Godot, editor), Assert.Single(candidates));

        candidates.Clear();
        SystemApplicationProbeSource.AddWindowsUserGodotInstallations(candidates, files["missing"], home);
        Assert.Equal([standard, versioned], candidates.Select(candidate => candidate.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FindVersionedEditorFiles_RecognizesMacUnityEditorBundles()
    {
        var testRoot = Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(testRoot, "Unity", "Hub", "Editor");
        var executable = Path.Combine(
            root,
            "6000.3.13f1",
            "Unity.app",
            "Contents",
            "MacOS",
            "Unity");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            TestApplicationExecutable.Create(executable);

            var detected = SystemApplicationProbeSource.FindVersionedEditorFiles(
                root,
                "Unity.app",
                "Contents",
                "MacOS",
                "Unity");

            Assert.Equal([executable], detected);
            Assert.True(SystemApplicationProbeSource.TryCreateInstallation(
                LocalApplicationKind.Unity,
                executable,
                out var installation));
            Assert.Equal("6000.3.13f1", installation.Version);
        }
        finally
        {
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    private sealed class FakeProbeSource(IReadOnlyList<LocalApplicationInstallation> applications) : IApplicationProbeSource
    {
        public IEnumerable<LocalApplicationInstallation> FindApplications() => applications;
    }

    private sealed class TestExecutables : IDisposable
    {
        private readonly string root;

        private TestExecutables(string root)
        {
            this.root = root;
        }

        public string this[string name] => Path.Combine(root, name);

        public static TestExecutables Create(params string[] names)
        {
            var executables = new TestExecutables(Path.Combine(Path.GetTempPath(), "Lakona.Hub.Tests", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(executables.root);
            foreach (var name in names)
            {
                TestApplicationExecutable.Create(executables[name]);
            }

            return executables;
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
