using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lakona.ProjectSystem;

namespace Lakona.Hub;

public sealed record ProjectCreationChoice(string Id, string DisplayName)
{
    public override string ToString() => DisplayName;
}

public sealed class ProjectCreationForm : INotifyPropertyChanged
{
    public static readonly ProjectCreationChoice Unity = new("unity", "Unity");
    public static readonly ProjectCreationChoice Tuanjie = new("tuanjie", "Tuanjie");
    public static readonly ProjectCreationChoice Godot = new("godot", "Godot");
    public static readonly ProjectCreationChoice Web = new("web", "Web");
    public static readonly ProjectCreationChoice Console = new("console", "Console");

    private readonly HubLocalization localization;
    private string projectName = "MyGame";
    private string outputDirectory = DefaultOutputDirectory();
    private ProjectCreationChoice selectedClient = Unity;
    private ProjectCreationChoice? selectedClientVersion;
    private ProjectCreationChoice selectedTransport = null!;
    private ProjectCreationChoice selectedSerializer = null!;
    private ProjectCreationChoice selectedNuGetForUnitySource = null!;
    private ProjectCreationChoice selectedMembershipProvider = null!;
    private bool isCreating;
    private LakonaProjectCreationStage creationStage = LakonaProjectCreationStage.Preparing;

    public ProjectCreationForm(HubLocalization? localization = null)
    {
        this.localization = localization ?? new HubLocalization();
        this.localization.PropertyChanged += Localization_PropertyChanged;
        RebuildLocalizedOptions();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public HubText Text => localization.Text;

    public IReadOnlyList<ProjectCreationChoice> ClientOptions { get; private set; } = [];

    public ObservableCollection<ProjectCreationChoice> ClientVersionOptions { get; } = [];

    public IReadOnlyList<ProjectCreationChoice> TransportOptions { get; private set; } = [];

    public IReadOnlyList<ProjectCreationChoice> SerializerOptions { get; private set; } = [];

    public IReadOnlyList<ProjectCreationChoice> NuGetForUnitySourceOptions { get; private set; } = [];

    public IReadOnlyList<ProjectCreationChoice> MembershipProviderOptions { get; private set; } = [];

    public string ProjectName
    {
        get => projectName;
        set => SetField(ref projectName, value);
    }

    public string OutputDirectory
    {
        get => outputDirectory;
        set => SetField(ref outputDirectory, value);
    }

    public ProjectCreationChoice SelectedClient
    {
        get => selectedClient;
        set
        {
            if (value is null)
            {
                return;
            }

            var normalized = ClientOptions.FirstOrDefault(option => option.Id == value.Id) ?? value;
            if (SetField(ref selectedClient, normalized))
            {
                RefreshClientOptions();
            }
        }
    }

    public ProjectCreationChoice? SelectedClientVersion
    {
        get => selectedClientVersion;
        set => SetField(ref selectedClientVersion, value);
    }

    public ProjectCreationChoice SelectedTransport
    {
        get => selectedTransport;
        set
        {
            if (value is not null)
            {
                SetField(ref selectedTransport, value);
            }
        }
    }

    public ProjectCreationChoice SelectedSerializer
    {
        get => selectedSerializer;
        set
        {
            if (value is not null)
            {
                SetField(ref selectedSerializer, value);
            }
        }
    }

    public ProjectCreationChoice SelectedNuGetForUnitySource
    {
        get => selectedNuGetForUnitySource;
        set
        {
            if (value is not null)
            {
                SetField(ref selectedNuGetForUnitySource, value);
            }
        }
    }

    public ProjectCreationChoice SelectedMembershipProvider
    {
        get => selectedMembershipProvider;
        set
        {
            if (value is not null)
            {
                SetField(ref selectedMembershipProvider, value);
            }
        }
    }

    public bool IsCreating
    {
        get => isCreating;
        set
        {
            if (value)
            {
                creationStage = LakonaProjectCreationStage.Preparing;
                OnPropertyChanged(nameof(CreationProgressValue));
                OnPropertyChanged(nameof(CreationProgressText));
            }

            SetField(ref isCreating, value);
        }
    }

    public double CreationProgressValue => creationStage switch
    {
        LakonaProjectCreationStage.Preparing => 10,
        LakonaProjectCreationStage.RestoringClientDependencies => 25,
        LakonaProjectCreationStage.WritingProject => 65,
        LakonaProjectCreationStage.GeneratingWebSdk => 75,
        LakonaProjectCreationStage.InitializingGit => 85,
        LakonaProjectCreationStage.Completed => 100,
        _ => 0
    };

    public string CreationProgressText => creationStage switch
    {
        LakonaProjectCreationStage.Preparing => Text.ProjectCreationPreparing,
        LakonaProjectCreationStage.RestoringClientDependencies => Text.ProjectCreationRestoringDependencies,
        LakonaProjectCreationStage.WritingProject => Text.ProjectCreationWritingFiles,
        LakonaProjectCreationStage.GeneratingWebSdk => Text.GeneratingWebSdk,
        LakonaProjectCreationStage.InitializingGit => Text.ProjectCreationInitializingGit,
        LakonaProjectCreationStage.Completed => Text.ProjectCreationCompleting,
        _ => Text.ProjectCreationPreparing
    };

    public bool HasClientVersion => ClientVersionOptions.Count > 0;

    public bool UsesNuGetForUnity => SelectedClient.Id is "unity" or "tuanjie";

    public string ClientVersionHint => Text.ClientVersionHint(HasClientVersion);

    public string TransportHint => Text.TransportHint(SelectedTransport.Id);

    public string SerializerHint => Text.SerializerHint(SelectedSerializer.Id);

    public string MembershipProviderHint => Text.MembershipProviderHint(SelectedMembershipProvider.Id);

    public string TargetPath
    {
        get
        {
            if (string.IsNullOrWhiteSpace(OutputDirectory) || string.IsNullOrWhiteSpace(ProjectName))
            {
                return Text.TargetPathMissing;
            }

            try
            {
                if (!LakonaProjectCreationRules.IsValidProjectName(ProjectName)
                    || !Path.IsPathFullyQualified(OutputDirectory.Trim())) return Text.InvalidProjectPath;
                return Path.GetFullPath(Path.Combine(OutputDirectory.Trim(), ProjectName.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Text.InvalidProjectPath;
            }
        }
    }

    public string ValidationMessage
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ProjectName))
            {
                return Text.ProjectNameRequired;
            }

            if (!LakonaProjectCreationRules.IsValidProjectName(ProjectName))
            {
                return Text.InvalidProjectName;
            }

            if (string.IsNullOrWhiteSpace(OutputDirectory))
            {
                return Text.OutputLocationRequired;
            }

            try
            {
                if (!Path.IsPathFullyQualified(OutputDirectory.Trim()))
                {
                    return Text.FullOutputPathRequired;
                }
                _ = Path.GetFullPath(OutputDirectory.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Text.InvalidOutputPath;
            }

            if (HasClientVersion && SelectedClientVersion is null)
            {
                return Text.ClientVersionRequired;
            }

            return Text.ConfigurationReady;
        }
    }

    public bool CanCreate => !IsCreating && HasValidConfiguration;

    public LakonaProjectCreationRequest CreateRequest(string? clientEditorPath = null)
    {
        if (!HasValidConfiguration)
        {
            throw new InvalidOperationException(ValidationMessage);
        }

        return new LakonaProjectCreationRequest(
            ProjectName.Trim(),
            Path.GetFullPath(OutputDirectory.Trim()),
            SelectedClient.Id switch
            {
                "unity" => LakonaClientEngine.Unity,
                "tuanjie" => LakonaClientEngine.Tuanjie,
                "godot" => LakonaClientEngine.Godot,
                "console" => LakonaClientEngine.Console,
                "web" => LakonaClientEngine.Web,
                _ => throw new InvalidOperationException($"Unsupported client: {SelectedClient.Id}")
            },
            SelectedClientVersion?.Id switch
            {
                "2022" => LakonaClientEngineVersion.Unity2022,
                "6.0" => LakonaClientEngineVersion.Unity60,
                "6.3" => LakonaClientEngineVersion.Unity63,
                "1.6.7" => LakonaClientEngineVersion.Tuanjie167,
                "4.6" => LakonaClientEngineVersion.Godot46,
                null => null,
                var value => throw new InvalidOperationException($"Unsupported client version: {value}")
            },
            SelectedTransport.Id switch
            {
                "tcp" => LakonaTransport.Tcp,
                "websocket" => LakonaTransport.WebSocket,
                "kcp" => LakonaTransport.Kcp,
                _ => throw new InvalidOperationException($"Unsupported transport: {SelectedTransport.Id}")
            },
            SelectedSerializer.Id == "json" ? LakonaSerializer.Json : LakonaSerializer.MemoryPack,
            SelectedNuGetForUnitySource.Id == "openupm"
                ? LakonaNuGetForUnitySource.OpenUpm
                : LakonaNuGetForUnitySource.Embedded,
            LakonaDeploymentProfile.None,
            SelectedMembershipProvider.Id switch
            {
                "memory" => LakonaMembershipProvider.Memory,
                "postgres" => LakonaMembershipProvider.Postgres,
                "redis" => LakonaMembershipProvider.Redis,
                "mysql" => LakonaMembershipProvider.MySql,
                _ => throw new InvalidOperationException($"Unsupported membership provider: {SelectedMembershipProvider.Id}")
            },
            clientEditorPath);
    }

    internal HubCreationDraft CaptureDraft() => new(
        ProjectName,
        OutputDirectory,
        SelectedClient.Id,
        SelectedClientVersion?.Id,
        SelectedTransport.Id,
        SelectedSerializer.Id,
        SelectedNuGetForUnitySource.Id,
        SelectedMembershipProvider.Id);

    internal void ReportProgress(LakonaProjectCreationProgress progress)
    {
        creationStage = progress.Stage;
        OnPropertyChanged(nameof(CreationProgressValue));
        OnPropertyChanged(nameof(CreationProgressText));
    }

    internal void ApplyDraft(HubCreationDraft? draft)
    {
        if (draft is null)
        {
            return;
        }

        ProjectName = draft.ProjectName;
        OutputDirectory = draft.OutputDirectory;
        SelectedClient = ClientOptions.FirstOrDefault(option => option.Id == draft.ClientId) ?? Unity;
        SelectedClientVersion = ClientVersionOptions.FirstOrDefault(option => option.Id == draft.ClientVersionId)
                                ?? ClientVersionOptions.FirstOrDefault();
        SelectedTransport = TransportOptions.FirstOrDefault(option => option.Id == draft.TransportId) ?? SelectedTransport;
        SelectedSerializer = SerializerOptions.FirstOrDefault(option => option.Id == draft.SerializerId) ?? SelectedSerializer;
        SelectedNuGetForUnitySource = NuGetForUnitySourceOptions.FirstOrDefault(option => option.Id == draft.NuGetSourceId)
                                     ?? SelectedNuGetForUnitySource;
        SelectedMembershipProvider = MembershipProviderOptions.FirstOrDefault(option => option.Id == draft.MembershipProviderId)
                                     ?? MembershipProviderOptions[0];
    }

    private void Localization_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HubLocalization.Text))
        {
            RebuildLocalizedOptions();
        }
    }

    private void RebuildLocalizedOptions()
    {
        var clientId = selectedClient?.Id ?? Unity.Id;
        var clientVersionId = selectedClientVersion?.Id;
        var transportId = selectedTransport?.Id ?? LakonaProjectCreationRules.DefaultTransport.ToString().ToLowerInvariant();
        var serializerId = selectedSerializer?.Id ?? LakonaProjectCreationRules.DefaultSerializer.ToString().ToLowerInvariant();
        var nuGetSourceId = selectedNuGetForUnitySource?.Id ?? "openupm";
        var membershipProviderId = selectedMembershipProvider?.Id ?? "memory";

        ClientOptions =
        [
            new ProjectCreationChoice(Unity.Id, "Unity"),
            new ProjectCreationChoice(Tuanjie.Id, Text.Tuanjie),
            new ProjectCreationChoice(Godot.Id, "Godot"),
            new ProjectCreationChoice(Console.Id, "Console"),
            Web
        ];
        TransportOptions = [new("websocket", "WebSocket"), new("tcp", "TCP"), new("kcp", "KCP")];
        SerializerOptions = [new("json", "JSON"), new("memorypack", "MemoryPack")];
        NuGetForUnitySourceOptions = [new("openupm", "OpenUPM"), new("embedded", Text.EmbeddedPackages)];
        MembershipProviderOptions =
        [
            new("memory", Text.InMemory),
            new("postgres", "PostgreSQL"),
            new("redis", "Redis"),
            new("mysql", "MySQL")
        ];

        selectedClient = Find(ClientOptions, clientId);
        selectedTransport = Find(TransportOptions, transportId);
        selectedSerializer = Find(SerializerOptions, serializerId);
        selectedNuGetForUnitySource = Find(NuGetForUnitySourceOptions, nuGetSourceId);
        selectedMembershipProvider = Find(MembershipProviderOptions, membershipProviderId);

        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(ClientOptions));
        OnPropertyChanged(nameof(TransportOptions));
        OnPropertyChanged(nameof(SerializerOptions));
        OnPropertyChanged(nameof(NuGetForUnitySourceOptions));
        OnPropertyChanged(nameof(MembershipProviderOptions));
        OnPropertyChanged(nameof(SelectedClient));
        OnPropertyChanged(nameof(SelectedTransport));
        OnPropertyChanged(nameof(SelectedSerializer));
        OnPropertyChanged(nameof(SelectedNuGetForUnitySource));
        OnPropertyChanged(nameof(SelectedMembershipProvider));
        OnPropertyChanged(nameof(TransportHint));
        OnPropertyChanged(nameof(SerializerHint));
        OnPropertyChanged(nameof(MembershipProviderHint));
        OnPropertyChanged(nameof(CreationProgressText));
        RefreshClientOptions(clientVersionId);
    }

    private void RefreshClientOptions(string? preferredVersionId = null)
    {
        RefreshWebOptions();
        ClientVersionOptions.Clear();
        foreach (var version in VersionsFor(SelectedClient.Id))
        {
            ClientVersionOptions.Add(version);
        }

        SelectedClientVersion = ClientVersionOptions.FirstOrDefault(version => version.Id == preferredVersionId)
                                ?? ClientVersionOptions.FirstOrDefault();
        if (!UsesNuGetForUnity)
        {
            SelectedNuGetForUnitySource = NuGetForUnitySourceOptions[0];
        }

        NotifyDerivedProperties();
    }

    private (string Transport, string Serializer)? previousProfile;

    private void RefreshWebOptions()
    {
        if (SelectedClient.Id == Web.Id)
        {
            previousProfile ??= (SelectedTransport.Id, SelectedSerializer.Id);
            TransportOptions = [Find(TransportOptions, "websocket")];
            SerializerOptions = [Find(SerializerOptions, "json")];
            SelectedTransport = TransportOptions[0];
            SelectedSerializer = SerializerOptions[0];
        }
        else if (previousProfile is { } saved)
        {
            previousProfile = null;
            TransportOptions = [new("websocket", "WebSocket"), new("tcp", "TCP"), new("kcp", "KCP")];
            SerializerOptions = [new("json", "JSON"), new("memorypack", "MemoryPack")];
            SelectedTransport = Find(TransportOptions, saved.Transport);
            SelectedSerializer = Find(SerializerOptions, saved.Serializer);
        }
        else return;
        OnPropertyChanged(nameof(TransportOptions));
        OnPropertyChanged(nameof(SerializerOptions));
        OnPropertyChanged(nameof(SelectedTransport));
        OnPropertyChanged(nameof(SelectedSerializer));
    }

    private ProjectCreationChoice[] VersionsFor(string clientId) => clientId switch
    {
        "unity" => [new("2022", "Unity 2022 LTS"), new("6.0", "Unity 6.0"), new("6.3", "Unity 6.3")],
        "tuanjie" => [new("1.6.7", Text.TuanjieVersion)],
        "godot" => [new("4.6", "Godot 4.6")],
        "console" or "web" => [],
        _ => throw new InvalidOperationException($"Unsupported client: {clientId}")
    };

    private static ProjectCreationChoice Find(IReadOnlyList<ProjectCreationChoice> choices, string id) =>
        choices.First(choice => choice.Id == id);

    private bool HasValidConfiguration => ValidationMessage == Text.ConfigurationReady;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        NotifyDerivedProperties();
        return true;
    }

    private void NotifyDerivedProperties()
    {
        OnPropertyChanged(nameof(TargetPath));
        OnPropertyChanged(nameof(ValidationMessage));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(HasClientVersion));
        OnPropertyChanged(nameof(UsesNuGetForUnity));
        OnPropertyChanged(nameof(ClientVersionHint));
        OnPropertyChanged(nameof(TransportHint));
        OnPropertyChanged(nameof(SerializerHint));
        OnPropertyChanged(nameof(MembershipProviderHint));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string DefaultOutputDirectory()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(string.IsNullOrWhiteSpace(documents) ? Environment.CurrentDirectory : documents, "Lakona Projects");
    }
}
