using Lakona.ProjectSystem.Packaging;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Lakona.ProjectSystem.Tests.Packaging;

public sealed class BuildIdentityTests
{
    internal static byte[] Compile(string assembly, params string[] tags)
    {
        var attributes = string.Join("\n", tags.Select(tag =>
            $"[assembly: System.Reflection.AssemblyMetadata(\"LakonaBuildTag\", \"{tag}\")]"));
        var project = CSharpCompilation.Create(assembly, [CSharpSyntaxTree.ParseText(attributes)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var output = new MemoryStream();
        var result = project.Emit(output, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return output.ToArray();
    }

    [Fact]
    public void PublishedAssemblyMustCarryOneMatchingTag()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "Game.dll");
            foreach (var tags in new string[][] { [], ["Prod3"], ["Dev1", "Prod3"] })
            {
                File.WriteAllBytes(path, Compile("Game", tags));
                Assert.Throws<InvalidOperationException>(() => BuildTagReader.VerifyAssembly(path, "Dev1"));
            }
            File.WriteAllBytes(path, Compile("Game", "Dev1"));
            BuildTagReader.VerifyAssembly(path, "Dev1");
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("<PropertyGroup Condition=\"'$(Configuration)'=='Release'\"><LakonaBuildTag>Dev1</LakonaBuildTag></PropertyGroup>")]
    [InlineData("<PropertyGroup><LakonaBuildTag>Dev1</LakonaBuildTag><LakonaBuildTag>Prod3</LakonaBuildTag></PropertyGroup>")]
    [InlineData("<PropertyGroup><LakonaBuildTag>Prod3</LakonaBuildTag></PropertyGroup>")]
    public void AnUnresolvedOrStalePropertyCannotBePackagedOrOverwritten(string group)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var xml = $"<Project>{group}</Project>";
            var path = Path.Combine(root.FullName, "BuildTag.props");
            File.WriteAllText(path, xml);
            var project = Path.Combine(root.FullName, "App", "Server.App.csproj");
            Assert.Throws<InvalidOperationException>(() => BuildTagReader.Read(project, "Dev1"));
            Assert.Throws<InvalidOperationException>(() => LakonaProjectBuildTag.SaveInServerDirectory(root.FullName, "New", "Dev1"));
            Assert.Equal(xml, File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }
}
