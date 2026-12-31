using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.PackageVersions;

public sealed class PackageVersionGraphRepositoryTests
{
    [Fact]
    public void Package_versions_are_bumped_for_changed_dependency_graph()
    {
        var repository = new GitRepositoryReader(RepositoryRoot.Find());
        var result = ReleaseVersionGuard.Packages(new GitChangeSetReader(repository, GuardRange.FromEnvironment("LAKONA_VERSION_GUARD")));
        Assert.True(result.Succeeded, result.ToString());
    }
}
