namespace Lakona.Tool.Cli.Options;

// For write commands accepting only named, single-valued options. Consume
// every argument before resolving defaults or opening the destination.
internal static class CommandValues
{
    internal static IReadOnlyDictionary<string, string> Parse(string command, ReadOnlySpan<string> args,
        params string[] allowed)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
        {
            var option = args[i];
            if (!allowed.Contains(option, StringComparer.Ordinal))
                throw new CliUsageException($"Unknown {command} option '{option}'.");
            if (i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) ||
                args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CliUsageException($"Missing value for {option}.");
            if (!values.TryAdd(option, args[i + 1]))
                throw new CliUsageException($"Duplicate {command} option '{option}'.");
        }
        return values;
    }
}
