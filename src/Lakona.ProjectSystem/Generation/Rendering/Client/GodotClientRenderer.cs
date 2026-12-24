using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;
using Lakona.ProjectSystem.Generation.Rendering.Common;

namespace Lakona.ProjectSystem.Generation.Rendering.Client;

internal sealed class GodotClientRenderer : IClientRenderer
{
    public bool Supports(ClientEngine engine)
    {
        return engine == ClientEngine.Godot;
    }

    public void AddFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        builder.AddFile("Client/project.godot", RenderProjectGodot(spec));
        builder.AddFile("Client/Client.csproj", RenderClientProject(spec));
        builder.AddFile("Client/Theme/LakonaTheme.tres", GodotClientAssetTemplates.RenderTheme());
        builder.AddFile("Client/Game.tscn", GodotClientAssetTemplates.RenderGameScene());
        AddClientCodeFiles(spec, builder);
    }

    internal static string RenderClientProject(LakonaProjectSpec spec)
    {
        var packageReferences = PackageReferenceRenderer.RenderSdkPackageReferences(
            DependencyPlanner.Create(ProjectTarget.GodotClient, spec).PackageReferences);

        return $$"""
        <Project Sdk="Godot.NET.Sdk/{{ClientEngineVersions.GodotSdk}}">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
            <EnableDynamicLoading>true</EnableDynamicLoading>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <RootNamespace>Client</RootNamespace>
            <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
            <NuGetAudit>false</NuGetAudit>
            <LakonaRpcGeneratedNamespace>Client.Generated</LakonaRpcGeneratedNamespace>
          </PropertyGroup>

          <ItemGroup>
            <ProjectReference Include="..\{{System.Security.SecurityElement.Escape(spec.SharedDirectory)}}\Shared.csproj" />
          </ItemGroup>

          <ItemGroup>
        {{packageReferences}}
          </ItemGroup>
        </Project>
        """;
    }

    internal static string RenderProjectGodot(LakonaProjectSpec spec)
    {
        return $$"""
        ; Engine configuration file.
        ; It's best edited using the editor UI and not directly,
        ; since the parameters that go here are not all obvious.

        config_version=5

        [application]

        config/name="{{spec.Name}}"
        run/main_scene="res://Game.tscn"
        config/features=PackedStringArray("{{ClientEngineVersions.Godot}}", "C#")

        [display]

        window/size/viewport_width=800
        window/size/viewport_height=600
        window/size/resizable=true

        [dotnet]

        project/assembly_name="Client"
        """;
    }

    private static void AddClientCodeFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        builder.AddFile("Client/Scripts/Game/GameClient.cs", GodotClientCodeTemplates.RenderGameClient());
        builder.AddFile("Client/Scripts/Game/GameClient.cs.uid", GodotClientAssetTemplates.RenderUid(GodotClientAssetTemplates.GameClientUid));
        builder.AddFile("Client/Scripts/Game/GameScene.cs", GodotClientCodeTemplates.RenderGameScene(spec));
        builder.AddFile("Client/Scripts/Game/GameScene.cs.uid", GodotClientAssetTemplates.RenderUid(GodotClientAssetTemplates.GameSceneScriptUid));
    }
}
