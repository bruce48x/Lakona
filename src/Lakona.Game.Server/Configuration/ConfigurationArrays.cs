using System.Collections;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;

namespace Lakona.Game.Server.Configuration;

// Keep source paths alongside bound values, without adding provider metadata to public options.
internal static class ConfigurationArrays
{
    internal static string PathAt<T>(this IReadOnlyList<T> values, int index, string parent) =>
        values is IndexedList<T> indexed ? indexed.Paths[index] : $"{parent}:{index}";

    internal static IReadOnlyList<T> ReadIndexed<T>(IConfigurationSection section, Func<IConfigurationSection, T> bind)
    {
        var items = section.GetChildren().ToArray();
        if (items.Length == 0) return [];
        return new IndexedList<T>(items.Select(bind).ToArray(), items.Select(item => item.Path).ToArray());
    }

    internal static string? Scalar(IConfigurationSection section, IConfiguration? source)
    {
        var value = section.Value;
        if (value is { Length: > 0 } || source is not IConfigurationRoot root) return value;

        // The .NET JSON providers flatten [] to an empty string. Only the
        // winning provider can supply that marker. A blank environment value
        // must never accidentally clear listeners from a lower layer.
        foreach (var provider in root.Providers.Reverse())
        {
            if (!provider.TryGet(section.Path, out var raw)) continue;
            if (raw is null) throw new InvalidOperationException($"{section.Path} must be an array.");
            if (raw.Length == 0 && provider is JsonConfigurationProvider or JsonStreamConfigurationProvider)
                return "[]";
            break;
        }
        return value;
    }

    internal static IReadOnlyList<T> ReadObjects<T>(
        IConfigurationSection section, IConfiguration source, Func<IConfigurationSection, T> bind)
    {
        if (Scalar(section, source) is not { } json)
            return ReadIndexed(section, item =>
            {
                if (item.Value is not null || !item.GetChildren().Any())
                    throw new InvalidOperationException($"{item.Path} must be an object.");
                CheckChildren(item);
                return bind(item);
            });

        // A scalar replaces every indexed child, even when the array is empty.
        // Project objects into the same paths the indexed binder consumes. Nested
        // arrays remain scalar arrays so an explicit [] always means empty.
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected an array.");
            var result = new List<T>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var path = $"{section.Path}:{result.Count.ToString(CultureInfo.InvariantCulture)}";
                if (element.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"{path} must be an object.");
                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                ProjectObject(element, path, values);
                using var root = new ConfigurationManager();
                root.AddInMemoryCollection(values);
                result.Add(bind(root.GetSection(path)));
            }
            return result;
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException($"{section.Path} must be a valid JSON array when configured as a string value.", error);
        }
    }

    private static void CheckChildren(IConfigurationSection section)
    {
        foreach (var child in section.GetChildren())
        {
            if (child.Value is not null) continue;
            if (!child.GetChildren().Any()) throw new InvalidOperationException($"{child.Path} must not be null.");
            CheckChildren(child);
        }
    }

    private static void ProjectObject(JsonElement element, string path, Dictionary<string, string?> values)
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = $"{path}:{property.Name}";
            if (property.Name.Contains(':') || !values.TryAdd(key, null))
                throw new InvalidOperationException($"{key} must identify a single configuration property.");
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                ProjectObject(property.Value, key, values);
                continue;
            }
            values[key] = property.Value.ValueKind switch
            {
                JsonValueKind.Null => throw new InvalidOperationException($"{key} must not be null."),
                JsonValueKind.String => property.Value.GetString(),
                _ => property.Value.GetRawText()
            };
        }
    }

    private sealed class IndexedList<T>(T[] values, string[] paths) : IReadOnlyList<T>
    {
        internal string[] Paths => paths;
        public int Count => values.Length;
        public T this[int index] => values[index];
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)values).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
