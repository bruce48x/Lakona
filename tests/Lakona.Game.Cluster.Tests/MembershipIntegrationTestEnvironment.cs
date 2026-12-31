using Xunit;

namespace Lakona.Game.Cluster.Tests;

internal static class MembershipIntegrationTestEnvironment
{
    private const string RequiredEnvironmentVariable = "LAKONA_REQUIRE_MEMBERSHIP_PROVIDER_TESTS";

    internal static Task<string> ReadInstallerAsync(string provider, string script, CancellationToken ct)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "CONTRIBUTING.md")))
                return File.ReadAllTextAsync(Path.Combine(directory.FullName, "src",
                    $"Lakona.Game.Clustering.{provider}", "database", script), ct);
        }

        throw new DirectoryNotFoundException($"Could not find repository root from '{AppContext.BaseDirectory}'.");
    }

    public static string RequireConnectionString(string variable)
        => ResolveConnectionString(
            variable,
            Environment.GetEnvironmentVariable(variable),
            string.Equals(
                Environment.GetEnvironmentVariable(RequiredEnvironmentVariable),
                "true",
                StringComparison.OrdinalIgnoreCase));

    internal static string ResolveConnectionString(string variable, string? value, bool isRequired)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        if (isRequired)
        {
            throw new InvalidOperationException(
                $"{RequiredEnvironmentVariable}=true requires {variable}; skipping a mandatory Membership provider contract is not allowed.");
        }

        Assert.Skip($"Set {variable} to run this Membership provider contract.");
        return null!;
    }
}
