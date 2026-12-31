using System.Text;
using System.Text.Json;

namespace Lakona.ProjectSystem.Packaging.Server;

// The development output loads a loose DLL. Full packages always select
// the installed version. Only the base setting in the private copy may change.
internal static class ServerPackageSettings
{
    private const string BaseFile = "appsettings.json";
    private const string Watcher = "Lakona:Hotfix:DebugWatcher";

    internal static Task PrepareAsync(string staging, CancellationToken token)
    {
        var path = Path.Combine(staging, BaseFile);
        return File.Exists(path) ? CheckAsync(path, prepare: true, token) : Task.CompletedTask;
    }

    internal static async Task ValidateAsync(string root, CancellationToken token)
    {
        foreach (var path in Directory.EnumerateFiles(root, "appsettings*.json"))
        {
            var name = Path.GetFileName(path);
            if (name.Equals(BaseFile, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase))
                await CheckAsync(path, prepare: false, token).ConfigureAwait(false);
        }
    }

    private static async Task CheckAsync(string path, bool prepare, CancellationToken token)
    {
        try
        {
            Encoding encoding;
            byte[] json;
            using (var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true))
            {
                json = Encoding.UTF8.GetBytes(await reader.ReadToEndAsync(token).ConfigureAwait(false));
                encoding = reader.CurrentEncoding;
            }

            var setting = FindWatcher(json);
            if (setting is not { Enabled: true } enabled) return;
            if (!prepare) throw new JsonException("Development reload conflicts with the installed version.");

            // Preserve comments, casing, unrelated values and the original encoding.
            var content = string.Concat(Encoding.UTF8.GetString(json, 0, enabled.Start),
                "\"Off\"", Encoding.UTF8.GetString(json, enabled.End, json.Length - enabled.End));
            await File.WriteAllTextAsync(path, content, encoding, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw new InvalidOperationException(
                $"Cannot use '{Path.GetFileName(path)}' in a versioned server package. " +
                $"Set '{Watcher}' to 'Off' or omit it. {error.Message}", error);
        }
    }

    private readonly record struct Setting(bool Enabled, int Start, int End);

    private static Setting? FindWatcher(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected a settings object.");
        Setting? value = null;
        ReadSection(ref reader, "", ref value);
        if (reader.Read()) throw new JsonException("Unexpected trailing JSON.");
        return value;
    }

    // Configuration binding accepts case-insensitive and colon-delimited keys.
    private static void ReadSection(ref Utf8JsonReader reader, string prefix, ref Setting? value)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = prefix + reader.GetString();
            if (!reader.Read()) throw new JsonException("Missing configuration value.");
            if (Watcher.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                if (value.HasValue) throw new JsonException("The watcher setting is ambiguous.");
                if (reader.TokenType != JsonTokenType.String)
                    throw new JsonException("Expected 'On' or 'Off'.");
                var text = reader.GetString();
                var enabled = string.Equals(text, "On", StringComparison.OrdinalIgnoreCase);
                if (!enabled && !string.Equals(text, "Off", StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Expected 'On' or 'Off'.");
                value = new Setting(enabled, checked((int)reader.TokenStartIndex), checked((int)reader.BytesConsumed));
            }
            else if (Watcher.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonException($"Expected an object for '{key}'.");
                ReadSection(ref reader, key + ":", ref value);
            }
            else reader.Skip();
        }
    }
}
