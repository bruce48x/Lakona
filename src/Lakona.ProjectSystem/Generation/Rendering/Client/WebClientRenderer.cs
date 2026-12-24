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
        AddClientFiles(spec, builder);
        builder.AddFile("Server/App/WebPreview.cs", Read("WebPreview.cs.txt"));
    }

    internal static void AddClientFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        foreach (var file in new[] { "index.html", "main.js", "style.css" })
        {
            var content = Read(file);
            if (file == "main.js")
                content = content.Replace("ws://127.0.0.1:20000/ws", $"ws://127.0.0.1:{spec.ServerPort}/ws");
            builder.AddFile($"Client/{file}", content);
        }
    }

    internal static string Read(string name)
    {
        using var stream = typeof(WebClientRenderer).Assembly.GetManifestResourceStream("Lakona.Web." + name)
            ?? throw new InvalidOperationException($"Missing Web template {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
