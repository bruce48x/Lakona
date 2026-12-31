using System.Text;
using System.Xml.Linq;

namespace Lakona.ProjectSystem;

internal sealed class ProjectTextFile
{
    private static readonly Encoding[] Encodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true), new UTF8Encoding(true, true)
    ];
    private static readonly Encoding Default = new UTF8Encoding(false, true);
    private readonly Encoding encoding;

    internal ProjectTextFile(byte[]? bytes)
    {
        Bytes = bytes;
        encoding = Default;
        if (bytes == null) return;
        encoding = Encodings.FirstOrDefault(e => bytes.AsSpan().StartsWith(e.Preamble)) ?? Default;
        Text = encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
        if (Text.Contains('\0')) throw new InvalidDataException("Cannot safely edit text with embedded null characters.");
    }

    internal byte[]? Bytes { get; }
    internal string? Text { get; }

    internal byte[] Encode(string path, string content)
    {
        if (Path.GetFileName(path) is "lakona.js" or "lakona.d.ts") return Default.GetBytes(content);
        if (Text != null)
        {
            var first = Text.IndexOfAny(['\r', '\n']);
            if (first >= 0)
                content = content.ReplaceLineEndings(Text.AsSpan(first).StartsWith("\r\n") ? "\r\n" : Text[first].ToString());
        }
        byte[] updated = [.. encoding.GetPreamble(), .. encoding.GetBytes(content)];
        if (Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".config" or ".props")
        {
            using var stream = new MemoryStream(updated);
            var xml = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
            if (!string.Equals(xml.ToString(SaveOptions.DisableFormatting),
                    XDocument.Parse(content, LoadOptions.PreserveWhitespace).ToString(SaveOptions.DisableFormatting),
                    StringComparison.Ordinal))
                throw new InvalidDataException($"XML encoding disagrees with the declaration: {path}");
        }
        return updated;
    }
}
