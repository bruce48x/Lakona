using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal sealed class WebClientRenderer : IClientRenderer
{
    internal const string PreviewStartup = """
        if (args is ["--export-web", var output])
        {
            Lakona.Game.Web.WebAssets.WriteTo(output);
            return 0;
        }
        await using var preview = await WebPreview.StartAsync();

        """ + "\n";

    public bool Supports(ClientEngine engine) => engine == ClientEngine.Web;

    public void AddFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        foreach (var file in new[] { "index.html", "main.js", "style.css" })
            builder.AddFile($"Client/{file}", Read(file));
        builder.AddFile("Server/App/WebPreview.cs", Read("WebPreview.cs.txt"));
    }

    private static string Read(string name)
    {
        using var stream = typeof(WebClientRenderer).Assembly.GetManifestResourceStream("Lakona.Web." + name)
            ?? throw new InvalidOperationException($"Missing Web template {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
