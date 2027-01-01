using System.Text.Json;
using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Common;
using Lakona.ProjectSystem.Generation.Rendering.Docs;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal static class AdditionalClientRenderer
{
    public static void Render(LakonaProjectSpec spec, GenerationPlanBuilder builder, ClientEndpoint endpoint, bool arena)
    {
        var engine = spec.ClientEngine;
        var unity = ClientEnginePolicy.IsUnityCompatible(engine);
        var godot = engine == ClientEngine.Godot;
        var ignore = GitRenderer.RenderGitIgnore(unity, godot).Replace("/Client/", "/");
        if (engine == ClientEngine.Web) ignore += "\n/lakona.js\n/lakona.d.ts\n";
        builder.AddFile("Client/.gitignore", ignore);
        builder.AddFile("Client/.gitattributes", GitRenderer.RenderGitAttributes(engine).Replace("/Client/", "/"));
        if (engine == ClientEngine.Web)
        {
            builder.AddFile("Client/README.md", $$"""
                # {{spec.Name}} Web client

                {{GeneratedProjectGuideRenderer.WebRestoreInstructions(spec.Name)}}

                Serve this directory over HTTP and connect to a running WebSocket
                endpoint using the Web JSON profile. Keep your changes outside
                the generated SDK files.
                """);
        }

        if (arena)
        {
            if (unity) new UnityClientRenderer().AddFiles(spec, builder);
            else if (godot) new GodotClientRenderer().AddFiles(spec, builder);
            else if (engine == ClientEngine.Console) new ConsoleClientRenderer().AddFiles(spec, builder);
            else WebClientRenderer.AddClientFiles(spec, builder);
            return;
        }
        if (engine == ClientEngine.Web)
        {
            builder.AddFile("Client/index.html", """
                <!doctype html>
                <html lang="en">
                <meta charset="utf-8">
                <meta name="lakona-client" content="web">
                <title>Lakona</title>
                <p id="status">Connecting…</p>
                <script type="module" src="./main.js"></script>
                </html>
                """);
            builder.AddFile("Client/lakona-connection.js", $$"""
                import { LakonaGameClient } from "./lakona.js"
                export function createClient(callbacks = {}) {
                  return new LakonaGameClient({ url: "{{JsonEncodedText.Encode(endpoint.Url)}}" }, callbacks)
                }
                """);
            builder.AddFile("Client/main.js", WebClientRenderer.Read("minimal.js"));
            return;
        }

        if (unity)
        {
            UnityClientRenderer.AddProjectFiles(spec, builder);
            UnityClientRenderer.AddEditorFiles(builder);
            builder.AddFile("Client/Assets/LakonaConnection.cs", Connection(endpoint));
            builder.AddFile("Client/Assets/LakonaConnection.cs.meta", UnityClientAssetTemplates.RenderMonoScriptMeta(UnityClientAssetTemplates.GameClientGuid));
            builder.AddFile("Client/Assets/GameController.cs", SceneController(true));
            builder.AddFile("Client/Assets/GameController.cs.meta", UnityClientAssetTemplates.RenderMonoScriptMeta(UnityClientAssetTemplates.GameControllerGuid));
            builder.AddFile("Client/Assets/Scenes/Game.unity", UnityClientAssetTemplates.RenderSceneHeader());
            builder.AddFile("Client/Assets/Scenes/Game.unity.meta", UnityClientAssetTemplates.RenderSceneMeta(UnityClientAssetTemplates.GameSceneGuid));
            builder.AddFile("Client/ProjectSettings/EditorBuildSettings.asset", UnityClientAssetTemplates.RenderGameEditorBuildSettings());
            return;
        }

        builder.AddFile("Client/LakonaConnection.cs", Connection(endpoint));
        if (godot)
        {
            builder.AddFile("Client/project.godot", GodotClientRenderer.RenderProjectGodot(spec));
            builder.AddFile("Client/Client.csproj", GodotClientRenderer.RenderClientProject(spec));
            builder.AddFile("Client/GameController.cs", SceneController(false));
            builder.AddFile("Client/Game.tscn", """
                [gd_scene load_steps=2 format=3]

                [ext_resource type="Script" path="res://GameController.cs" id="1"]

                [node name="Game" type="Node"]
                script = ExtResource("1")
                """);
        }
        else
        {
            builder.AddFile("Client/Client.csproj", ConsoleClientRenderer.RenderClientProject(spec, minimal: true));
            builder.AddFile("Client/Program.cs", """
                await using var client = LakonaConnection.Create();
                await client.ConnectAsync();
                Console.WriteLine("Connected");
                """);
        }
    }

    private static string Connection(ClientEndpoint endpoint)
    {
        var transport = endpoint.Transport == LakonaTransport.WebSocket
            ? $"new WsTransport(\"{JsonEncodedText.Encode(endpoint.Url)}\")"
            : $"new {endpoint.Transport}Transport(\"{JsonEncodedText.Encode(endpoint.Host)}\", {endpoint.Port})";
        return $$"""
            using Client.Generated;
            using Lakona.Game.Client;
            using Lakona.Rpc.Serializer.{{endpoint.Serializer}};
            using Lakona.Rpc.Transport.{{endpoint.Transport}};

            public static class LakonaConnection
            {
                public static LakonaGameClient Create(params object[] callbacks)
                {
                    var options = new LakonaGameClientOptions({{transport}}, new {{endpoint.Serializer}}RpcSerializer());
                    return new LakonaGameClient(options, callbacks);
                }
            }
            """;
    }

    private static string SceneController(bool unity)
    {
        var start = unity ? """
                [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
                private static void Load() => new GameObject("Lakona").AddComponent<GameController>();

                private async void Start()
            """ : "    public override async void _Ready()";
        var exit = unity ? "private async void OnDestroy()" : "public override async void _ExitTree()";
        return $$"""
            #nullable enable
            using Client.Generated;
            using {{(unity ? "UnityEngine" : "Godot")}};

            public partial class GameController : {{(unity ? "MonoBehaviour" : "Node")}}
            {
                private LakonaGameClient? client;

            {{start}}
                {
                    client = LakonaConnection.Create();
                    try
                    {
                        await client.ConnectAsync();
                        {{(unity ? "Debug.Log" : "GD.Print")}}("Connected");
                    }
                    catch (System.Exception error)
                    {
                        {{(unity ? "Debug.LogError" : "GD.PushError")}}(error.Message);
                    }
                }

                {{exit}}
                {
                    if (client != null) await client.DisposeAsync();
                }
            }
            """;
    }
}
