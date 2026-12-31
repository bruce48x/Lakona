using System.Text;
using System.Xml.Linq;
using Lakona.Game.Web;
using Xunit;

namespace Lakona.ProjectSystem.Tests;

public sealed class ClientFileTransactionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Lakona-Publish-").FullName;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Stage() => Directory.CreateDirectory(FilePublication.NewStage(root)).FullName;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ExistingXmlKeepsItsEncodingBomAndLineEndings(int kind)
    {
        Encoding encoding = kind switch { 0 => new UTF8Encoding(false), 1 => Encoding.UTF8, 2 => Encoding.Unicode, _ => Encoding.BigEndianUnicode };
        var path = Path.Combine(root, "App.csproj");
        File.WriteAllText(path, $"<?xml version=\"1.0\" encoding=\"{encoding.WebName}\"?>\r\n<Project>\r\n</Project>", encoding);
        var files = new ClientFileTransaction(root);
        files.Changes[path] = files.Read(path)!.Replace("</Project>", "  <!--设计-->\n</Project>");
        files.Publish(Stage(), Token);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(encoding.GetPreamble(), bytes.Take(encoding.GetPreamble().Length));
        Assert.Contains("设计", XDocument.Load(path).ToString());
        Assert.DoesNotContain("\n", File.ReadAllText(path).Replace("\r\n", ""));
        var next = new ClientFileTransaction(root);
        next.Read(path);
        File.WriteAllText(path, File.ReadAllText(path), kind == 0 ? Encoding.UTF8 : new UTF8Encoding(false));
        Assert.Throws<IOException>(next.Validate);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
