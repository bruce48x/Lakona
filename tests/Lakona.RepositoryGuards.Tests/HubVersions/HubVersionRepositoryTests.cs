using Lakona.VersionGuard.PackageVersions;
using Lakona.VersionGuard;
using Xunit;

namespace Lakona.RepositoryGuards.Tests.HubVersions;

public sealed class HubVersionRepositoryTests
{
    [Fact]
    public void HubVersion_is_bumped_for_changed_release_inputs()
    {
        var repository = new GitRepositoryReader(RepositoryRoot.Find());
        var result = ReleaseVersionGuard.Hub(new GitChangeSetReader(repository, GuardRange.FromEnvironment("LAKONA_HUB_VERSION_GUARD")));
        Assert.True(result.Succeeded, result.ToString());
    }
}
