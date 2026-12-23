using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Text;

namespace Lakona.Tool.Cli.Options;

internal static class NewProjectOptionParser
{
    private static readonly string[] NewOptions =
    [
        "--name",
        "--output",
        "--client-engine",
        "--client-engine-version",
        "--transport",
        "--serializer",
        "--nugetforunity-source",
        "--deploy-profile",
        "--membership-provider"
    ];

    public static NewProjectOptions Parse(string[] args) => Parse(args, global::ToolText.Current);

    internal static NewProjectOptions Parse(string[] args, global::ToolText text)
    {
        string? name = null;
        string? outputPath = null;
        var clientEngine = LakonaClientEngine.Unity;
        LakonaClientEngineVersion? clientEngineVersion = null;
        var transport = LakonaProjectCreationRules.DefaultTransport;
        var serializer = LakonaProjectCreationRules.DefaultSerializer;
        var nuGetForUnitySource = LakonaNuGetForUnitySource.OpenUpm;
        var deployProfile = LakonaDeploymentProfile.None;
        var membershipProvider = LakonaMembershipProvider.Memory;
        var presence = NewProjectOptionPresence.None;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--name":
                    name = ReadOptionValue(args, ref index, "--name", text);
                    presence |= NewProjectOptionPresence.Name;
                    break;
                case "--output":
                    outputPath = ReadOptionValue(args, ref index, "--output", text);
                    presence |= NewProjectOptionPresence.OutputPath;
                    break;
                case "--client-engine":
                    clientEngine = ParseClientEngine(ReadOptionValue(args, ref index, "--client-engine", text), text);
                    presence |= NewProjectOptionPresence.ClientEngine;
                    break;
                case "--client-engine-version":
                    clientEngineVersion = ParseClientEngineVersion(
                        ReadOptionValue(args, ref index, "--client-engine-version", text),
                        text);
                    presence |= NewProjectOptionPresence.ClientEngineVersion;
                    break;
                case "--transport":
                    transport = ParseTransport(ReadOptionValue(args, ref index, "--transport", text), text);
                    presence |= NewProjectOptionPresence.Transport;
                    break;
                case "--serializer":
                    serializer = ParseSerializer(ReadOptionValue(args, ref index, "--serializer", text), text);
                    presence |= NewProjectOptionPresence.Serializer;
                    break;
                case "--nugetforunity-source":
                    nuGetForUnitySource = ParseNuGetForUnitySource(ReadOptionValue(args, ref index, "--nugetforunity-source", text), text);
                    presence |= NewProjectOptionPresence.NuGetForUnitySource;
                    break;
                case "--deploy-profile":
                    deployProfile = ParseDeploymentProfile(ReadOptionValue(args, ref index, "--deploy-profile", text), text);
                    presence |= NewProjectOptionPresence.DeployProfile;
                    break;
                case "--membership-provider":
                    membershipProvider = ParseMembershipProvider(
                        ReadOptionValue(args, ref index, "--membership-provider", text), text);
                    presence |= NewProjectOptionPresence.MembershipProvider;
                    break;
                default:
                    throw CreateUnsupportedArgumentException(args[index], NewOptions, text);
            }
        }

        if ((presence & (NewProjectOptionPresence.ClientEngine | NewProjectOptionPresence.ClientEngineVersion)) ==
            (NewProjectOptionPresence.ClientEngine | NewProjectOptionPresence.ClientEngineVersion))
        {
            ValidateClientEngineVersion(clientEngine, clientEngineVersion, text);
        }

        return new NewProjectOptions(
            name,
            outputPath,
            clientEngine,
            transport,
            serializer,
            nuGetForUnitySource,
            deployProfile,
            membershipProvider,
            presence,
            clientEngineVersion);
    }

    private static LakonaClientEngine ParseClientEngine(string value, global::ToolText text)
    {
        return ValidateChoice("--client-engine", value, new Dictionary<string, LakonaClientEngine>(StringComparer.Ordinal)
        {
            ["unity"] = LakonaClientEngine.Unity,
            ["tuanjie"] = LakonaClientEngine.Tuanjie,
            ["godot"] = LakonaClientEngine.Godot,
            ["console"] = LakonaClientEngine.Console,
            ["web"] = LakonaClientEngine.Web
        }, text);
    }

    private static LakonaClientEngineVersion ParseClientEngineVersion(string value, global::ToolText text)
    {
        return ValidateChoice("--client-engine-version", value, new Dictionary<string, LakonaClientEngineVersion>(StringComparer.Ordinal)
        {
            ["2022"] = LakonaClientEngineVersion.Unity2022,
            ["6.0"] = LakonaClientEngineVersion.Unity60,
            ["6.3"] = LakonaClientEngineVersion.Unity63,
            ["1.6.7"] = LakonaClientEngineVersion.Tuanjie167,
            ["4.6"] = LakonaClientEngineVersion.Godot46
        }, text);
    }

    internal static void ValidateClientEngineVersion(
        LakonaClientEngine engine,
        LakonaClientEngineVersion? version,
        global::ToolText text)
    {
        var supportedVersions = LakonaProjectCreationRules.GetSupportedClientEngineVersions(engine);
        if (version is null || supportedVersions.Contains(version.Value))
        {
            return;
        }

        var value = LakonaProjectOptionText.ToCliValue(version.Value);
        var engineValue = LakonaProjectOptionText.ToCliValue(engine);
        var supportedValues = supportedVersions
            .Select(LakonaProjectOptionText.ToCliValue)
            .ToArray();
        throw new CliUsageException(text.UnsupportedClientEngineVersion(value, engineValue, supportedValues));
    }

    private static LakonaTransport ParseTransport(string value, global::ToolText text)
    {
        return ValidateChoice("--transport", value, new Dictionary<string, LakonaTransport>(StringComparer.Ordinal)
        {
            ["tcp"] = LakonaTransport.Tcp,
            ["websocket"] = LakonaTransport.WebSocket,
            ["kcp"] = LakonaTransport.Kcp
        }, text);
    }

    private static LakonaSerializer ParseSerializer(string value, global::ToolText text)
    {
        return ValidateChoice("--serializer", value, new Dictionary<string, LakonaSerializer>(StringComparer.Ordinal)
        {
            ["json"] = LakonaSerializer.Json,
            ["memorypack"] = LakonaSerializer.MemoryPack
        }, text);
    }

    private static LakonaNuGetForUnitySource ParseNuGetForUnitySource(string value, global::ToolText text)
    {
        return ValidateChoice("--nugetforunity-source", value, new Dictionary<string, LakonaNuGetForUnitySource>(StringComparer.Ordinal)
        {
            ["embedded"] = LakonaNuGetForUnitySource.Embedded,
            ["openupm"] = LakonaNuGetForUnitySource.OpenUpm
        }, text);
    }

    private static LakonaDeploymentProfile ParseDeploymentProfile(string value, global::ToolText text)
    {
        return ValidateChoice("--deploy-profile", value, new Dictionary<string, LakonaDeploymentProfile>(StringComparer.Ordinal)
        {
            ["none"] = LakonaDeploymentProfile.None,
            ["compose"] = LakonaDeploymentProfile.Compose
        }, text);
    }

    private static LakonaMembershipProvider ParseMembershipProvider(string value, global::ToolText text)
    {
        return ValidateChoice("--membership-provider", value, new Dictionary<string, LakonaMembershipProvider>(StringComparer.Ordinal)
        {
            ["memory"] = LakonaMembershipProvider.Memory,
            ["postgres"] = LakonaMembershipProvider.Postgres,
            ["redis"] = LakonaMembershipProvider.Redis,
            ["mysql"] = LakonaMembershipProvider.MySql
        }, text);
    }

    private static string ReadOptionValue(string[] args, ref int index, string optionName, global::ToolText text)
    {
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            throw new CliUsageException(text.MissingValue(optionName));
        }

        return args[++index];
    }

    private static T ValidateChoice<T>(string optionName, string value, IReadOnlyDictionary<string, T> supportedValues, global::ToolText text)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (supportedValues.TryGetValue(normalized, out var result))
        {
            return result;
        }

        var supportedKeys = supportedValues.Keys.ToArray();
        var suggestion = GetValueSuggestion(optionName, normalized, supportedKeys);
        throw new CliUsageException(text.UnsupportedValue(value, optionName, supportedKeys, suggestion));
    }

    private static global::CliUsageException CreateUnsupportedArgumentException(string argument, IReadOnlyList<string> supportedOptions, global::ToolText text)
    {
        if (!argument.StartsWith("--", StringComparison.Ordinal))
        {
            return new global::CliUsageException(text.UnexpectedArgument(argument));
        }

        var suggestion = GetClosestMatch(argument, supportedOptions);
        return new global::CliUsageException(text.UnsupportedOption(argument, suggestion));
    }

    private static string? GetValueSuggestion(string optionName, string value, IReadOnlyCollection<string> supportedValues)
    {
        if (optionName == "--transport" && value is "ws" or "websocket transport")
        {
            return "websocket";
        }

        return GetClosestMatch(value, supportedValues);
    }

    private static string? GetClosestMatch(string value, IReadOnlyCollection<string> candidates)
    {
        var best = candidates
            .Select(candidate => new { Value = candidate, Distance = GetEditDistance(value, candidate) })
            .OrderBy(candidate => candidate.Distance)
            .FirstOrDefault();

        return best is not null && best.Distance <= 2 ? best.Value : null;
    }

    private static int GetEditDistance(string left, string right)
    {
        var distances = new int[left.Length + 1, right.Length + 1];

        for (var i = 0; i <= left.Length; i++)
        {
            distances[i, 0] = i;
        }

        for (var j = 0; j <= right.Length; j++)
        {
            distances[0, j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                distances[i, j] = Math.Min(
                    Math.Min(distances[i - 1, j] + 1, distances[i, j - 1] + 1),
                    distances[i - 1, j - 1] + cost);
            }
        }

        return distances[left.Length, right.Length];
    }
}
