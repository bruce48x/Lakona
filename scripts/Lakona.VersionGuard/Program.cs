using System.Text.Json;
using Lakona.VersionGuard.PackageVersions;

namespace Lakona.VersionGuard;

internal static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length < 3 || args[1] is not ("packages" or "hub" or "all"))
                throw new ArgumentException("Expected repository, guard scope and comparison mode.");

            var repository = new GitRepositoryReader(args[0]);
            var range = args switch
            {
                [_, _, "staged"] => GuardRange.Staged,
                [_, _, "worktree"] => GuardRange.Worktree,
                [_, _, "development"] => GuardRange.Development,
                [_, _, "commits", var baseline, var head] => GuardRange.Commits(baseline, head),
                _ => throw new ArgumentException("Expected staged, development, worktree or commits <base> <head>.")
            };
            var comparison = new GitChangeSetReader(repository, range);
            var results = new List<CheckResult>();
            if (args[1] is "all" or "packages")
                results.Add(ReleaseVersionGuard.Packages(comparison));
            if (args[1] is "all" or "hub")
                results.Add(ReleaseVersionGuard.Hub(comparison));

            Console.WriteLine(JsonSerializer.Serialize(new { Protocol = 1, Mode = args[2], Checks = results }));
            return results.All(result => result.Succeeded) ? 0 : 1;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                         IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            Console.Error.WriteLine($"Cannot determine the release version range or inputs. {exception.Message}");
            return 3;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Version guard failed to execute. {exception.Message}");
            return 2;
        }
    }
}
