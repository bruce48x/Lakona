using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed partial class LakonaProjectCreatorTests
{
    [Theory]
    [InlineData("Docs", "// docs", "lakona.js")]
    [InlineData("Site", "// LakonaGameClient", "lakona.d.ts")]
    [InlineData("Client", "import { LakonaGameClient } from \"./lakona.js\"", "lakona.js")]
    [InlineData("Client", "// docs", null)]
    public async Task WebSdk_DiscoveryDoesNotAuthorizeWriting(string name, string main, string? existing)
    {
        var root = CreateTempRoot();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var client = WebFixture(root, name, main);
            if (existing != null) File.WriteAllText(Path.Combine(client, existing), "// hand-written");
            Assert.Equal(name, Assert.Single(new LakonaProjectInspector().Inspect(root).Clients).Name);
            var generator = new LakonaWebSdkGenerator();
            var missing = Path.Combine(root, "missing-dotnet");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => generator.GenerateAsync(root, dotNetPath: missing, cancellationToken: token));
            Assert.Contains(name, error.Message);
            if (existing != null)
            {
                var conflict = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => generator.GenerateAsync(root, name, missing, token));
                Assert.Contains(existing, conflict.Message);
                Assert.Contains("--overwrite", conflict.Message);
            }
            foreach (var asset in new[] { "lakona.js", "lakona.d.ts" })
            {
                var path = Path.Combine(client, asset);
                if (asset == existing) Assert.Equal("// hand-written", File.ReadAllText(path));
                else Assert.False(File.Exists(path));
            }
            Assert.Empty(Directory.EnumerateDirectories(root, ".*"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task WebSdk_PlanBindsContractTreeAndIndividualReceipts()
    {
        var root = CreateTempRoot();
        var token = TestContext.Current.CancellationToken;
        try
        {
            var client = WebFixture(root, "Renamed", "import { LakonaGameClient } from \"./lakona.js\"");
            var generator = new LakonaWebSdkGenerator();
            var original = generator.Plan(root);
            Assert.Empty(original.Unconfirmed);
            var source = Path.Combine(root, "Shared", "Inventory.cs");
            File.WriteAllText(source, "public class Inventory {}");
            await Assert.ThrowsAsync<IOException>(() => generator.ExecuteAsync(original, cancellationToken: token));
            var fresh = generator.Plan(root);
            File.AppendAllText(source, "// edited");
            Assert.Throws<IOException>(fresh.Files.Validate);
            var js = Path.Combine(client, "lakona.js");
            var types = Path.Combine(client, "lakona.d.ts");
            var generated = Game.Web.WebSdkFile.Generated("lakona.js", "export {}");
            File.WriteAllText(js, generated);
            File.WriteAllText(types, generated);
            var plan = generator.Plan(root);
            Assert.Equal(types, Assert.Single(plan.Conflicts));
            Assert.Throws<InvalidOperationException>(() => plan.Authorize(true));
            var named = generator.Plan(root, "Renamed");
            named.Authorize(true);
            File.AppendAllText(js, "// edited");
            await Assert.ThrowsAsync<IOException>(() => generator.ExecuteAsync(named, true, cancellationToken: token));
            Assert.Equal(2, generator.Plan(root).Conflicts.Count);
            Directory.Move(client, Path.Combine(root, "Other"));
            Assert.Throws<IOException>(named.Files.Validate);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string WebFixture(string root, string name, string main)
    {
        foreach (var relative in new[] { "Shared/Shared.csproj", "Server/App/Server.App.csproj", "Server/Server.slnx",
                     "Server/Hotfix/Server.Hotfix.csproj" })
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path)) File.WriteAllText(path, "<Project/>");
        }
        var client = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        File.WriteAllText(Path.Combine(client, "index.html"), "<html/>");
        File.WriteAllText(Path.Combine(client, "main.js"), main);
        return client;
    }
}
