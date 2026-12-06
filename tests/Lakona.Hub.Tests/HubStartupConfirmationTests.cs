using Lakona.Hub.Updates;
using Xunit;

namespace Lakona.Hub.Tests;

[CollectionDefinition("Hub startup environment", DisableParallelization = true)]
public sealed class HubStartupEnvironmentCollection;

[Collection("Hub startup environment")]
public sealed class HubStartupConfirmationTests
{
    public static bool IsLinux => OperatingSystem.IsLinux();

    [Fact(Skip = "Requires Linux application data directories.", SkipUnless = nameof(IsLinux))]
    public void StartRecovery_SkipsWindowsInstallationForNewLinuxUser()
    {
        var root = Directory.CreateTempSubdirectory("Lakona.Hub.Startup.");
        var previousDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root.FullName, "missing"));
            Assert.Empty(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

            Assert.False(HubStartupConfirmation.StartRecovery());
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previousDataHome);
            root.Delete(recursive: true);
        }
    }
}
