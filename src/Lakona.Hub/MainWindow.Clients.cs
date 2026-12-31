using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Lakona.ProjectSystem;

namespace Lakona.Hub;

public sealed partial class MainWindow
{
    private async void GenerateWebSdk_Click(object? sender, RoutedEventArgs e)
    {
        if (ProjectFromSender(sender) is not { HasWebClients: true } project) return;
        var text = Localization.Text;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var generator = new LakonaWebSdkGenerator();
        var names = inspector.Inspect(project.Path).Clients.Where(c => c.Engine == LakonaProjectClient.Web)
            .Select(c => c.Name).ToArray();
        if (names.Length == 0)
        {
            RefreshClientList(project);
            ShowFeedback(text.WebSdkFailed);
            return;
        }
        var selection = new ComboBox
        {
            ItemsSource = names.Length > 1 ? names.Prepend(text.AllWebClients).ToArray() : names,
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var summary = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = text.Cancel };
        var run = new Button { Content = text.GenerateWebSdk };
        var overwrite = new CheckBox { Content = text.OverwriteWebSdk, IsVisible = false };
        LakonaWebSdkPlan? plan = null;
        void Preview()
        {
            plan = null;
            run.IsEnabled = overwrite.IsVisible = false;
            overwrite.IsChecked = false;
            var name = names.Length > 1 && selection.SelectedIndex == 0
                ? null : selection.SelectedItem as string ?? names[0];
            try
            {
                plan = generator.Plan(project.Path, name);
                var paths = plan.Targets.Select(Path.GetFileName)
                    .Select(n => $"{n}/lakona.js   ·   {n}/lakona.d.ts");
                var issues = plan.Unconfirmed.Concat(plan.Conflicts).ToArray();
                summary.Text = string.Join(Environment.NewLine, paths.Concat(
                    issues.Length == 0 ? [] : issues.Prepend(text.ReviewWebSdk)));
                overwrite.IsVisible = name != null && plan.Conflicts.Count > 0;
                run.IsEnabled = issues.Length == 0;
            }
            catch (Exception ex)
            {
                summary.Text = text.WebSdkFailed + Environment.NewLine + ex.Message;
            }
        }
        overwrite.IsCheckedChanged += (_, _) => run.IsEnabled = overwrite.IsVisible && overwrite.IsChecked == true;
        selection.SelectionChanged += (_, _) => Preview();
        Preview();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0), Children = { cancel, run }
        };
        DockPanel.SetDock(actions, Dock.Bottom);
        var dialog = new Window
        {
            Title = $"{text.GenerateWebSdk} · {project.Name}", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 520, Height = 320, MinWidth = 400, MinHeight = 250, FontFamily = FontFamily,
            Content = new DockPanel
            {
                Margin = new Thickness(24),
                Children =
                {
                    actions,
                    new ScrollViewer { Content = new StackPanel { Spacing = 14, Children = { selection, summary, overwrite } } }
                }
            }
        };
        var running = false;
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) =>
        {
            if (!running) return;
            args.Cancel = true;
            cancellation.Cancel();
        };
        run.Click += async (_, _) =>
        {
            if (plan == null || !run.IsEnabled || running) return;
            running = true;
            run.IsEnabled = selection.IsEnabled = overwrite.IsEnabled = false;
            summary.Text = text.GeneratingWebSdk;
            try
            {
                var paths = await generator.ExecuteAsync(plan, overwrite.IsChecked == true,
                    EnvironmentWorkflow.SdkExecutablePath, cancellation.Token);
                running = false;
                dialog.Close();
                RefreshClientList(project);
                ShowFeedback($"{text.WebSdkGenerated} · {string.Join(", ", paths.Select(Path.GetFileName))} {plan.CleanupNotice}");
            }
            catch (OperationCanceledException)
            {
                running = false;
                dialog.Close();
            }
            catch (Exception ex)
            {
                running = false;
                selection.IsEnabled = overwrite.IsEnabled = true;
                Preview();
                summary.Text = text.WebSdkFailed + Environment.NewLine + ex.Message + Environment.NewLine + summary.Text;
            }
        };
        await dialog.ShowDialog(this);
    }

    private void RefreshClientList(ProjectListItem project)
    {
        var refreshed = ProjectListItem.FromInspection(inspector.Inspect(project.Path),
            EnvironmentWorkflow.InstalledApplications, Localization, ServerEditorSelection.SelectedEditor,
            project.LastOpenedAtUtc, project.AddedAtUtc);
        refreshed.LastClientName = project.LastClientName;
        projectBrowser.AddOrReplace(refreshed);
        UpdateExperience();
    }

    private async void AddClient_Click(object? sender, RoutedEventArgs e)
    {
        if (ProjectFromSender(sender) is not { } project) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(windowLifetime.Token);
        var form = new ProjectCreationForm(new HubLocalization(Localization.Language)) { OutputDirectory = project.Path };
        var text = Localization.Text;
        var dialog = new Window
        {
            Title = $"{text.AddClient} · {project.Name}",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 540, Height = 660, MinWidth = 430, MinHeight = 400, FontFamily = FontFamily
        };
        var engine = new ComboBox { ItemsSource = form.ClientOptions, SelectedItem = form.SelectedClient };
        var version = new ComboBox { ItemsSource = form.ClientVersionOptions };
        var source = new ComboBox { ItemsSource = form.NuGetForUnitySourceOptions };
        var name = new TextBox { Text = "UnityProject" };
        var destination = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        var host = new TextBox { PlaceholderText = text.ClientHost };
        var transport = new ComboBox { ItemsSource = new[] { text.AutomaticClientSetting, "WebSocket", "TCP", "KCP" }, SelectedIndex = 0 };
        var serializer = new ComboBox { ItemsSource = new[] { text.AutomaticClientSetting, "JSON", "MemoryPack" }, SelectedIndex = 0 };
        var port = new TextBox { PlaceholderText = text.ClientPort };
        var arena = new CheckBox { Content = text.ClientArena };
        var endpoint = new CheckBox { Content = text.AddEndpoint };
        var fields = new StackPanel { Spacing = 8 };
        StackPanel Field(string label, Control control)
        {
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            var field = new StackPanel { Spacing = 3, Children = { new TextBlock { Text = label }, control } };
            fields.Children.Add(field);
            return field;
        }
        Field(text.ClientType, engine);
        var versionField = Field(text.ClientVersion, version);
        var sourceField = Field(text.NuGetForUnitySource, source);
        Field(text.ClientFolder, name);
        fields.Children.Add(destination);
        var connection = new StackPanel { Spacing = 6 };
        var protocol = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        Grid.SetColumn(serializer, 1);
        transport.HorizontalAlignment = serializer.HorizontalAlignment = HorizontalAlignment.Stretch;
        protocol.Children.Add(transport);
        protocol.Children.Add(serializer);
        connection.Children.Add(protocol);
        connection.Children.Add(host);
        connection.Children.Add(port);
        fields.Children.Add(new Expander
        {
            Header = text.Transport + " / " + text.Serializer,
            HorizontalAlignment = HorizontalAlignment.Stretch, Content = connection
        });
        fields.Children.Add(arena);
        fields.Children.Add(endpoint);
        var summary = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = text.Cancel };
        var back = new Button { Content = text.BackToOptions, IsVisible = false };
        var submit = new Button { Content = text.PreviewClient };
        var actions = new StackPanel
        {
            Spacing = 10, Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0), Children = { cancel, back, submit }
        };
        DockPanel.SetDock(actions, Dock.Bottom);
        dialog.Content = new DockPanel
        {
            Margin = new Thickness(24),
            Children =
            {
                actions,
                new ScrollViewer { Content = new StackPanel { Spacing = 16, Children = { fields, summary } } }
            }
        };

        void UpdateEngine()
        {
            if (engine.SelectedItem is not ProjectCreationChoice choice) return;
            var autoName = name.Text == form.SelectedClient.DisplayName + "Project";
            form.SelectedClient = choice;
            if (autoName) name.Text = choice.DisplayName + "Project";
            version.SelectedItem = form.SelectedClientVersion;
            source.SelectedItem = form.SelectedNuGetForUnitySource;
            versionField.IsVisible = form.HasClientVersion;
            sourceField.IsVisible = form.UsesNuGetForUnity && choice.Id != "tuanjie";
            protocol.IsVisible = choice.Id != "web";
        }

        void UpdatePath()
        {
            form.ProjectName = name.Text ?? "";
            destination.Text = form.TargetPath;
        }
        name.TextChanged += (_, _) => UpdatePath();
        engine.SelectionChanged += (_, _) => UpdateEngine();
        UpdateEngine();
        UpdatePath();

        var adder = new LakonaClientAdder();
        LakonaClientAddPlan? plan = null;
        var running = false;
        void Edit(string message)
        {
            plan = null;
            fields.IsVisible = true;
            back.IsVisible = false;
            submit.Content = text.PreviewClient;
            summary.Text = message;
        }
        back.Click += (_, _) => Edit("");
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, args) =>
        {
            if (!running) return;
            args.Cancel = true;
            cancellation.Cancel();
        };
        submit.Click += async (_, _) =>
        {
            try
            {
                if (plan == null)
                {
                    UpdatePath();
                    form.SelectedClientVersion = version.SelectedItem as ProjectCreationChoice;
                    if (source.SelectedItem is ProjectCreationChoice selected) form.SelectedNuGetForUnitySource = selected;
                    var request = form.CreateRequest(EnvironmentWorkflow.FindClientEditorPath(
                        form.SelectedClient.Id, form.SelectedClientVersion?.Id));
                    int? number = null;
                    if (!string.IsNullOrWhiteSpace(port.Text))
                    {
                        if (!int.TryParse(port.Text, out var value)) throw new ArgumentException(text.ClientPort);
                        number = value;
                    }
                    plan = adder.Plan(new(project.Path, request.ProjectName!, request.ClientEngine,
                        request.ClientEngineVersion,
                        Transport: !protocol.IsVisible ? null : transport.SelectedIndex switch
                        {
                            1 => LakonaTransport.WebSocket, 2 => LakonaTransport.Tcp, 3 => LakonaTransport.Kcp, _ => null
                        },
                        Serializer: !protocol.IsVisible ? null : serializer.SelectedIndex switch
                        {
                            1 => LakonaSerializer.Json, 2 => LakonaSerializer.MemoryPack, _ => null
                        },
                        Port: number, AddEndpoint: endpoint.IsChecked == true,
                        NuGetSource: request.NuGetForUnitySource, EditorPath: request.ClientEditorPath,
                        DotNetPath: EnvironmentWorkflow.SdkExecutablePath, Arena: arena.IsChecked == true,
                        Host: string.IsNullOrWhiteSpace(host.Text) ? null : host.Text.Trim()));
                    summary.Text = form.SelectedClient.DisplayName + " " + form.SelectedClientVersion + "\n\n" + plan;
                    fields.IsVisible = false;
                    back.IsVisible = true;
                    submit.Content = text.AddClient;
                    return;
                }

                running = true;
                submit.IsEnabled = back.IsEnabled = false;
                submit.Content = form.SelectedClient.Id == "web" ? text.GeneratingWebSdk : text.ProjectCreationPreparing;
                await adder.AddAsync(plan, cancellation.Token);
                running = false;
                dialog.Close();
                RefreshClientList(project);
                ShowFeedback(TrySaveUserSettings() ?? $"{text.ClientAdded} · {name.Text} {plan.Notice}");
            }
            catch (OperationCanceledException)
            {
                running = false;
                dialog.Close();
            }
            catch (Exception ex)
            {
                running = false;
                submit.IsEnabled = back.IsEnabled = true;
                Edit(ex.Message);
            }
        };
        await dialog.ShowDialog(this);
    }
}
