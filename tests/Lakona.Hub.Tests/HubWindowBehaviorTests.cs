using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lakona.Hub.Applications;
using Lakona.Hub.Sdk;
using Lakona.Hub.Updates;
using Xunit;

namespace Lakona.Hub.Tests;

[CollectionDefinition("Hub headless window", DisableParallelization = true)]
public sealed class HubHeadlessWindowCollection;

[Collection("Hub headless window")]
public sealed class HubWindowBehaviorTests
{
    [Fact]
    public void Window_applies_frame_state_and_project_creation_bindings()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lakona-hub-window-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // Avalonia is initialized once, on this test thread; the collection cannot run in parallel.
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
            AssertAddClient(directory);
            var localization = new HubLocalization(HubLanguage.English);
            var store = new HubUserSettingsStore(Path.Combine(directory, "settings.json"));
            var window = new MainWindow(localization, new HubUpdateService(), new HubSdkManager(),
                new InstalledApplicationCatalog(), new ManualApplicationStore(Path.Combine(directory, "applications.json")),
                store, store.Load(HubLanguage.English), enableStartupDetection: false,
                creationLogs: new FileFailureLogStore(directory, "creation"));
            try
            {
                window.Show();
                var frame = Assert.Single(window.GetLogicalDescendants().OfType<Border>(),
                    border => border.Classes.Contains("window-frame"));
                Dispatcher.UIThread.RunJobs();
                window.Hide();
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("inactive", frame.Classes);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.DoesNotContain("inactive", frame.Classes);

                window.WindowState = WindowState.Maximized;
                Assert.Contains("maximized", frame.Classes);
                window.WindowState = WindowState.Normal;
                Assert.DoesNotContain("maximized", frame.Classes);

                AssertNuGetForUnitySourceVisibility(window);
                AssertCreationFailure(window, directory);

                var minimize = Assert.Single(window.GetLogicalDescendants().OfType<Button>(),
                    button => Equals(ToolTip.GetTip(button), localization.Text.Minimize));
                minimize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(WindowState.Minimized, window.WindowState);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void AssertAddClient(string directory)
    {
        var root = Path.Combine(directory, "Multi");
        foreach (var relative in new[] { "Client/index.html", "Shared/Shared.csproj", "Server/Server.slnx",
                     "Server/App/Server.App.csproj", "Server/Hotfix/Server.Hotfix.csproj" })
        {
            var file = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "<Project/>");
        }
        var language = new HubLocalization(HubLanguage.English);
        var store = new HubUserSettingsStore(Path.Combine(directory, "multi-settings.json"));
        var settings = store.Load(HubLanguage.English) with { Projects = [new HubProjectSettings(root, null)] };
        var window = new MainWindow(language, new HubUpdateService(), new HubSdkManager(),
            new InstalledApplicationCatalog(), new ManualApplicationStore(Path.Combine(directory, "multi-apps.json")),
            store, settings, enableStartupDetection: false);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Single(Assert.Single(window.Projects).Clients);
            var more = window.GetVisualDescendants().OfType<Button>()
                .First(b => b.Classes.Contains("project-more") && b.IsEffectivelyVisible);
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var generate = Assert.Single(more.ContextMenu!.Items.OfType<MenuItem>(), item => Equals(item.Header, language.Text.GenerateWebSdk));
            Assert.True(generate.IsVisible);
            generate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var preview = Assert.Single(window.OwnedWindows);
            Assert.Contains(preview.GetLogicalDescendants().OfType<SelectableTextBlock>(), block => block.Text?.Contains("Client/lakona.js") == true);
            preview.Close();
            Dispatcher.UIThread.RunJobs();
            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var add = Assert.Single(more.ContextMenu!.Items.OfType<MenuItem>(), item => Equals(item.Header, language.Text.AddClient));
            add.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var dialog = Assert.Single(window.OwnedWindows);
            var controls = dialog.GetLogicalDescendants().ToArray();
            var engine = controls.OfType<ComboBox>().First(box => box.Items.Contains(ProjectCreationForm.Console));
            engine.SelectedItem = ProjectCreationForm.Console;
            Dispatcher.UIThread.RunJobs();
            var submit = Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, language.Text.PreviewClient));
            submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(language.Text.AddClient, submit.Content);
            var target = Path.Combine(root, "ConsoleProject");
            Assert.False(Directory.Exists(target));
            submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (dialog.IsVisible && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert.False(dialog.IsVisible);
            Assert.True(File.Exists(Path.Combine(target, "Client.csproj")));
            Assert.Equal(2, Assert.Single(window.Projects).Clients.Count);
            Assert.Equal("<Project/>", File.ReadAllText(Path.Combine(root, "Client", "index.html")));
            AssertWebPreviewScope(window, language, root);
        }
        finally { window.Close(); }
    }

    private static void AssertWebPreviewScope(MainWindow window, HubLocalization language, string root)
    {
        var bin = System.Security.SecurityElement.Escape(AppContext.BaseDirectory);
        File.WriteAllText(Path.Combine(root, "NuGet.Config"), "<configuration><packageSources><clear/></packageSources></configuration>");
        File.WriteAllText(Path.Combine(root, "Directory.Build.targets"), $$"""
            <Project>
              <ItemGroup>
                <PackageReference Remove="@(PackageReference)" />
                <CompilerVisibleProperty Include="LakonaProjectRole" />
                <AssemblyMetadata Include="LakonaProjectRole" Value="$(LakonaProjectRole)" />
                <Analyzer Include="{{bin}}Lakona.Game.Web.dll" Condition="'$(LakonaProjectRole)' == 'ServerApp'" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Shared", "Shared.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>
              <LakonaProjectRole>Shared</LakonaProjectRole></PropertyGroup></Project>
            """);
        void AddSite(string name)
        {
            var path = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            File.WriteAllText(Path.Combine(path, "index.html"), "<meta name=\"lakona-client\" content=\"web\">");
        }

        AddSite("Client");
        AddSite("ClientB");
        Dispatcher.UIThread.RunJobs();
        var more = window.GetVisualDescendants().OfType<Button>()
            .First(b => b.Classes.Contains("project-more") && b.IsEffectivelyVisible);
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var generate = Assert.Single(more.ContextMenu!.Items.OfType<MenuItem>(), item => Equals(item.Header, language.Text.GenerateWebSdk));
        generate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var preview = Assert.Single(window.OwnedWindows);
        var summary = Assert.Single(preview.GetLogicalDescendants().OfType<SelectableTextBlock>());
        Assert.Contains("ClientB/lakona.js", summary.Text);
        AddSite("ClientC");
        var run = Assert.Single(preview.GetLogicalDescendants().OfType<Button>(), b => Equals(b.Content, language.Text.GenerateWebSdk));
        run.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (preview.IsVisible && !run.IsEnabled && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert.False(preview.IsVisible, summary.Text);
        Assert.True(File.Exists(Path.Combine(root, "Client", "lakona.js")));
        Assert.True(File.Exists(Path.Combine(root, "ClientB", "lakona.d.ts")));
        Assert.Single(Directory.GetFiles(Path.Combine(root, "ClientC")));
        Assert.Equal(4, Assert.Single(window.Projects).Clients.Count);
    }

    private static void AssertCreationFailure(MainWindow window, string directory)
    {
        var form = window.CreationForm;
        form.SelectedClient = ProjectCreationForm.Console;
        form.OutputDirectory = directory;
        form.ProjectName = "Occupied";
        Directory.CreateDirectory(form.TargetPath);
        File.WriteAllText(Path.Combine(form.TargetPath, "keep.txt"), "keep");
        var draft = form.CaptureDraft();
        var create = window.FindControl<Button>("ContinueCreation")!;
        var overlay = window.FindControl<Border>("CreationFailureOverlay")!;
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(overlay.IsVisible);
        Assert.False(create.IsEffectivelyEnabled);
        Assert.Equal(form.Text.CreationFolderOccupied, window.FindControl<TextBlock>("CreationFailureSummary")!.Text);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(directory, "creation-*.log")));
        Assert.Contains("Stage: WritingProject", log);
        Assert.DoesNotContain(directory, log);
        window.FindControl<Button>("CopyCreationDiagnostics")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(form.Text.DiagnosticsCopied, window.FindControl<TextBlock>("CopyCreationLabel")!.Text);
        Assert.Equal(log, window.Clipboard!.TryGetTextAsync().GetAwaiter().GetResult());
        Assert.True(overlay.IsVisible);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(overlay.IsVisible);
        Assert.Equal(draft, form.CaptureDraft());
        Assert.True(create.IsEffectivelyEnabled);

        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert.True(overlay.IsVisible);
        Assert.Equal(form.Text.CopyDiagnostics, window.FindControl<TextBlock>("CopyCreationLabel")!.Text);
        window.FindControl<Button>("DismissCreationFailure")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(overlay.IsVisible);
        Assert.Equal(draft, form.CaptureDraft());
        Assert.Equal("keep", File.ReadAllText(Path.Combine(form.TargetPath, "keep.txt")));
    }

    private static void AssertNuGetForUnitySourceVisibility(MainWindow window)
    {
        var emptyActions = window.FindControl<WrapPanel>("EmptyProjectActions")!;
        var create = Assert.Single(emptyActions.Children.OfType<Button>(), button => button.Classes.Contains("primary"));
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var creation = window.FindControl<ScrollViewer>("CreateExperience")!;
        var form = window.CreationForm;
        var client = Assert.Single(creation.GetLogicalDescendants().OfType<ComboBox>(),
            box => ReferenceEquals(box.ItemsSource, form.ClientOptions));
        var sourceLabel = Assert.Single(creation.GetLogicalDescendants().OfType<TextBlock>(),
            label => label.Text == form.Text.NuGetForUnitySource);
        var sourceRow = Assert.IsType<StackPanel>(sourceLabel.GetLogicalParent());

        Assert.True(sourceRow.IsVisible);
        foreach (var (clientId, expected) in new[] { ("godot", false), ("tuanjie", true), ("console", false), ("unity", true) })
        {
            client.SelectedItem = form.ClientOptions.Single(option => option.Id == clientId);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(expected, sourceRow.IsVisible);
        }
    }
}
