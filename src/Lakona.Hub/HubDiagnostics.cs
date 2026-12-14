using System.Reflection;

namespace Lakona.Hub;

internal static class HubDiagnostics
{
    internal static string RedactPaths(string value)
    {
        var result = value;
        foreach (var (path, replacement) in SensitivePaths())
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                result = result.Replace(path, replacement, StringComparison.OrdinalIgnoreCase);
            }
        }

        return result;
    }

    private static IEnumerable<(string Path, string Replacement)> SensitivePaths()
    {
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "<USER_PROFILE>");
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "<LOCAL_APP_DATA>");
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "<APP_DATA>");
        yield return (Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), "<TEMP>");
    }

    internal static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "unknown";

    internal static string CreateIssueUrl(string title, string body)
    {
        return "https://github.com/bruce48x/Lakona/issues/new?labels=bug%2Chub&title=" +
               Uri.EscapeDataString(title) + "&body=" + Uri.EscapeDataString(body);
    }
}
