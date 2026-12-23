using Lakona.ProjectSystem;
using Lakona.Tool.Cli.Text;

namespace Lakona.Tool.Cli.Options;

internal sealed class NewProjectPrompter(global::ToolText text, global::ICliTerminal terminal)
{
    private static NewProjectOptions ApplyWebDefaults(NewProjectOptions options)
    {
        if (options.ClientEngine != LakonaClientEngine.Web) return options;
        if ((options.HasExplicit(NewProjectOptionPresence.Transport) && options.Transport != LakonaTransport.WebSocket) ||
            (options.HasExplicit(NewProjectOptionPresence.Serializer) && options.Serializer != LakonaSerializer.Json))
            throw new global::CliUsageException("Web requires --transport websocket --serializer json.");
        return options with
        {
            Transport = LakonaTransport.WebSocket,
            Serializer = LakonaSerializer.Json,
            Presence = options.Presence | NewProjectOptionPresence.Transport | NewProjectOptionPresence.Serializer
        };
    }

    public NewProjectOptions Complete(NewProjectOptions options)
    {
        options = ApplyWebDefaults(options);
        if (!RequiresPrompt(options))
        {
            return options;
        }

        if (terminal.IsInputRedirected)
        {
            throw new global::CliUsageException(text.MissingNonInteractiveNewOptions);
        }

        terminal.WriteLine(text.InteractiveNewHeader);

        if (!options.HasExplicit(NewProjectOptionPresence.Name))
        {
            options = options with
            {
                ProjectName = PromptText(text.ProjectNamePrompt, "MyGame"),
                Presence = options.Presence | NewProjectOptionPresence.Name
            };
        }

        if (!options.HasExplicit(NewProjectOptionPresence.ClientEngine))
        {
            options = options with
            {
                ClientEngine = PromptChoice(
                    text.ClientEnginePrompt,
                    [LakonaClientEngine.Unity, LakonaClientEngine.Tuanjie, LakonaClientEngine.Godot, LakonaClientEngine.Console, LakonaClientEngine.Web],
                    LakonaClientEngine.Unity),
                Presence = options.Presence | NewProjectOptionPresence.ClientEngine
            };
        }

        if (!options.HasExplicit(NewProjectOptionPresence.ClientEngineVersion) &&
            options.ClientEngine == LakonaClientEngine.Unity)
        {
            options = options with
            {
                ClientEngineVersion = PromptChoice(
                    text.ClientEngineVersionPrompt,
                    [
                        LakonaClientEngineVersion.Unity2022,
                        LakonaClientEngineVersion.Unity60,
                        LakonaClientEngineVersion.Unity63
                    ],
                    LakonaClientEngineVersion.Unity2022),
                Presence = options.Presence | NewProjectOptionPresence.ClientEngineVersion
            };
        }

        NewProjectOptionParser.ValidateClientEngineVersion(
            options.ClientEngine,
            options.ClientEngineVersion,
            text);

        options = ApplyWebDefaults(options);
        if (!options.HasExplicit(NewProjectOptionPresence.Transport))
        {
            options = options with
            {
                Transport = PromptChoice(
                    text.TransportPrompt,
                    [LakonaTransport.Tcp, LakonaTransport.WebSocket, LakonaTransport.Kcp],
                    options.Transport),
                Presence = options.Presence | NewProjectOptionPresence.Transport
            };
        }

        if (!options.HasExplicit(NewProjectOptionPresence.Serializer))
        {
            options = options with
            {
                Serializer = PromptChoice(
                    text.SerializerPrompt,
                    [LakonaSerializer.Json, LakonaSerializer.MemoryPack],
                    options.Serializer),
                Presence = options.Presence | NewProjectOptionPresence.Serializer
            };
        }

        return options;
    }

    private static bool RequiresPrompt(NewProjectOptions options)
    {
        return !options.HasExplicit(NewProjectOptionPresence.Name)
            || !options.HasExplicit(NewProjectOptionPresence.ClientEngine)
            || !options.HasExplicit(NewProjectOptionPresence.Transport)
            || !options.HasExplicit(NewProjectOptionPresence.Serializer);
    }

    private string PromptText(string label, string defaultValue)
    {
        terminal.Write($"{label} ({defaultValue}): ");
        var value = terminal.ReadLine();
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private T PromptChoice<T>(string label, IReadOnlyList<T> values, T defaultValue)
        where T : struct, Enum
    {
        while (true)
        {
            terminal.WriteLine($"{label}:");
            for (var i = 0; i < values.Count; i++)
            {
                terminal.WriteLine($"  {i + 1}) {ToPromptValue(values[i])}");
            }

            var defaultIndex = GetIndex(values, defaultValue) + 1;
            terminal.Write($"{label} ({defaultIndex}): ");
            var value = terminal.ReadLine();
            if (string.IsNullOrWhiteSpace(value))
            {
                return defaultValue;
            }

            if (int.TryParse(value.Trim(), out var selection) &&
                selection >= 1 &&
                selection <= values.Count)
            {
                return values[selection - 1];
            }

            terminal.WriteLine(text.InvalidSelection(value.Trim(), values.Count));
        }
    }

    private static string ToPromptValue<T>(T value)
        where T : struct, Enum
    {
        return value switch
        {
            LakonaClientEngine clientEngine => LakonaProjectOptionText.ToCliValue(clientEngine),
            LakonaClientEngineVersion clientEngineVersion => LakonaProjectOptionText.ToCliValue(clientEngineVersion),
            LakonaTransport transport => LakonaProjectOptionText.ToCliValue(transport),
            LakonaSerializer serializer => LakonaProjectOptionText.ToCliValue(serializer),
            _ => value.ToString()
        };
    }

    private static int GetIndex<T>(IReadOnlyList<T> values, T value)
        where T : struct, Enum
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (EqualityComparer<T>.Default.Equals(values[index], value))
            {
                return index;
            }
        }

        return 0;
    }
}
