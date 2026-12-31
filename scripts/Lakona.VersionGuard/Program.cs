using System.Reflection;
using System.Text.Json;
using Lakona.VersionGuard.PackageVersions;

namespace Lakona.VersionGuard;

internal static class Program
{
    private const int Protocol = 1;
    private static readonly string[] Scopes = ["packages", "hub"];
    private static readonly string? BuildId = typeof(Program).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "LakonaGuardBuildId")?.Value;

    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--self-check"])
            {
                if (!Guid.TryParseExact(BuildId, "N", out _))
                    throw new InvalidOperationException("This build has no preparation identity.");
                Console.WriteLine(JsonSerializer.Serialize(new { Protocol, BuildId, Scopes }));
                return 0;
            }

            if (args is ["--release-scope", var root, var before, var after])
            {
                Console.Write(ReleaseScope.Resolve(new GitRepositoryReader(root), before, after));
                return 0;
            }

            if (args.Length < 3 || (args[1] != "all" && !Scopes.Contains(args[1])))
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

            Console.WriteLine(JsonSerializer.Serialize(new { Protocol, BuildId, Mode = args[2], Checks = results }));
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
