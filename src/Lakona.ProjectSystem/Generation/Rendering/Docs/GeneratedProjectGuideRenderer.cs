using Lakona.ProjectSystem.Generation.Domain;
using Lakona.ProjectSystem.Generation.Planning;

namespace Lakona.ProjectSystem.Generation.Rendering.Docs;

internal sealed class GeneratedProjectGuideRenderer : IPlanContributor
{
    public void AddFiles(LakonaProjectSpec spec, GenerationPlanBuilder builder)
    {
        builder.AddFile("README.md", RenderReadme(spec));
        builder.AddFile("AGENTS.md", RenderAgentInstructions("Agent"));
        builder.AddFile("CLAUDE.md", RenderAgentInstructions("Claude"));
    }

    private static string RenderReadme(LakonaProjectSpec spec)
    {
        return $$"""
        # {{spec.Name}}

        Run a server-authoritative arena with a {{EngineDescription(spec)}}.
        The server simulates movement and combat at 20 Hz.

        ## 1. Start the server

        {{MembershipSetup(spec.MembershipProvider)}}

        {{(spec.ClientEngine == ClientEngine.Web ? WebRestoreInstructions() + "\n\n" : "")}}From this directory, run the following command and leave the terminal open.

        ```powershell
        lakona-tool run
        ```

        To build and start just the server with the .NET SDK, use these commands.

        ```powershell
        dotnet build "Server/Server.slnx"
        dotnet run --project "Server/App/Server.App.csproj" --no-build
        ```

        In a second terminal, check readiness before connecting.

        ```powershell
        Invoke-RestMethod http://127.0.0.1:20080/_lakona/health/ready
        ```

        {{ListenerSentence(spec.Transport)}}
        {{(spec.Transport == TransportKind.Kcp
            ? $"\nKCP uses UDP. Local runs use RPC keepalive to detect silent clients. When starting a published server directly, pass `{string.Join(' ', spec.ServerRunArguments)}` to enable the same checks."
            : "")}}

        ## 2. Try the arena

        {{ClientStartupSentence(spec.ClientEngine)}}

        ## 3. Try a live change

        With the server running, change `PlayerSpeed` from `5f` to `8f` in
        [GameRules.cs](Server/Hotfix/Game/GameRules.cs). Rebuild only Hotfix.

        ```powershell
        dotnet build "Server/Hotfix/Server.Hotfix.csproj" -p:LakonaHotfixReload=true
        ```

        `Lakona:Hotfix:DebugWatcher=On` watches `reload.signal`. Check the server
        log for activation{{(spec.ClientEngine == ClientEngine.Console
            ? ". The smoke command exits after printing `Smoke succeeded`. Run it again to verify that the updated server still accepts clients and publishes frames. This check does not measure movement speed."
            : " and move again.")}}
        A normal build prepares the next startup without signaling the running host. Restore `5f` and rebuild to undo the change.
        Changes to `Shared/` contracts or `Server/App/` state require a full rebuild
        and restart.

        ## Project Structure

        ```txt
        Shared/        Contracts, DTOs, RPC service interfaces, callback contracts
        Server/App/    Stable server host, actor state shells, actor messages, configuration
        Server/Hotfix/ Reloadable services, components, actor behaviors, actor startup, timer callbacks
        Client/        Generated client for the selected engine
        {{(spec.DeploymentProfile == DeploymentProfile.Compose ? "ops/           Deployment support files for the compose profile" : "")}}
        ```

        - Edit `Shared/Contracts/` for the RPC and callback contracts.
        - Edit `Server/App/appsettings.json` for listener, logging and session options.
        - Edit `Server/Hotfix/` for the login service, world simulation and gameplay rules.
        - Edit `Client/` for the input and presentation.

        ## Generated Options

        {{RenderGeneratedOptions(spec)}}

        ## Agent Skills

        The official Lakona Agent Skills are included under `.agents/skills/`.
        Commit this directory with the project so every developer and CI agent
        uses the guidance that matches the generated Lakona package versions.

        ## Runtime Model

        Clients submit direction after login and receive server-pushed world snapshots.
        Each snapshot replaces its predecessor. The arena endpoint uses `ReliablePush=false`
        to skip application-level replay. Use an endpoint with reliable push enabled for
        business events that must survive a reconnect.

        The hotfix actor startup path ensures the fixed local `GameWorldActor` exists
        before login or input RPC asks it for work. The actor owns all mutable player,
        monster, bullet, health, score, online, and respawn state. No database is used;
        restarting the server clears the world.

        ## Demo Rules

        - Enter a player name. A new name receives a new server-assigned `PlayerId`;
          an offline existing name restores its in-memory state; an online name is rejected.
        - Players automatically fire in their last movement direction every 0.5 seconds.
        - A monster spawns every 3 seconds, chases the nearest living online player,
          and deals contact damage with a cooldown.
        - Killing a monster awards 10 points. Killing a player awards half of the victim's
          pre-death score, rounded up; the victim keeps the same rounded half.
        - Dead players respawn after 5 seconds. When the server detects a disconnect,
          it hides the player and retains their state for the session resume window
          (60 seconds by default). Session expiry removes unclaimed player state.
        - With no connected players the world clock pauses until the next login or resume.
        - {{ProceduralArtSentence(spec.ClientEngine)}}

        ## Actor Call Model

        `call.Actors` is the node-local actor runtime for the process currently
        executing the hotfix service. RPC services that target actors whose
        placement may change should use generated typed actor selectors instead.

        Public instance methods in sealed partial `[HotfixBehaviorOf]` classes are the actor
        API. Stable `Server/App` code owns actor state and DTOs; replaceable
        `Server/Hotfix` code owns behavior.

        ```csharp
        public GameService(ActorAccess actors, ILakonaGameServer gameServer)
        {
            _actors = actors;
            _gameServer = gameServer;
        }

        var reply = await _actors.Startup<GameWorldActor>(GameWorldIds.Global).CallAsync(
            static behavior => behavior.LoginAsync,
            request);
        ```

        Actor `CallAsync` and `PostAsync` calls omit the optional `cancellationToken`
        argument by default. Add it only when your operation needs cancellation.

        Use generated typed actor selectors when business code should express
        placement:

        ```csharp
        await actors.Route<RoomActor>(roomId).CallAsync(static behavior => behavior.JoinAsync, request);      // Normal business path
        await actors.Local<RoomActor>(roomId).PostAsync(static behavior => behavior.RunTickAsync, request);   // Current node only after ownership is proven
        ```

        ## Client Notes

        {{ClientNotes(spec.ClientEngine)}}

        ## Tooling

        {{GitAttributesNotes(spec.ClientEngine)}}

        Create the initial deployable server zip:

        ```powershell
        lakona-tool server pack --runtime linux-x64
        ```

        Create future hotfix zips after the initial server package has shipped:

        ```powershell
        lakona-tool hotfix pack
        ```
        {{(spec.DeploymentProfile == DeploymentProfile.Compose
            ? "\nCompose deployment files were generated under `ops/` and should be reviewed before production use."
            : "")}}
        """;
    }

    internal static string WebRestoreInstructions(string? folder = null) => $$"""
        A clean checkout omits the generated `lakona.js` and `lakona.d.ts`.
        From the project root (the directory containing `Shared/`), run this
        command before opening the page and after changing Shared contracts.

        ```powershell
        lakona-tool client generate{{(folder is null ? "" : " --name " + folder)}}
        ```

        Generation requires the .NET 10 SDK and package restore access.
        Building the server alone does not regenerate these files.
        """;

    private static string RenderGeneratedOptions(LakonaProjectSpec spec)
    {
        var rows = new List<string>
        {
            "| Option | Value |",
            "| --- | --- |",
            $"| Client engine | {ProjectOptionText.ToCliValue(spec.ClientEngine)} |",
            $"| Client engine version | {ClientEngineVersionText(spec)} |",
            $"| Transport | {ProjectOptionText.ToCliValue(spec.Transport)} |",
            $"| Serializer | {ProjectOptionText.ToCliValue(spec.Serializer)} |",
            $"| Cluster membership | {ProjectOptionText.ToCliValue(spec.MembershipProvider)} |"
        };

        if (spec.ClientEngine is ClientEngine.Unity or ClientEngine.Tuanjie)
        {
            rows.Add($"| NuGet for Unity source | {ProjectOptionText.ToCliValue(spec.NuGetForUnitySource)} |");
        }

        rows.Add($"| Deploy profile | {ProjectOptionText.ToCliValue(spec.DeploymentProfile)} |");
        return string.Join(Environment.NewLine, rows);
    }

    private static string MembershipSetup(MembershipProviderKind provider) => provider switch
    {
        MembershipProviderKind.Memory =>
            "This project uses in-memory Membership for local single-node development. " +
            "Choose an external provider before running more than one server node.",
        MembershipProviderKind.Postgres =>
            "This project uses PostgreSQL Membership. Before startup, apply the single repeatable " +
            "`database/postgresql/membership.sql` file shipped by the `Lakona.Game.Clustering.Postgres` package, " +
            "then replace the placeholder `LakonaClusterPostgres` connection string.",
        MembershipProviderKind.Redis =>
            "This project uses Redis Membership. Replace the placeholder `LakonaClusterRedis` connection string. " +
            "For production, enable Redis persistence and configure `maxmemory-policy noeviction`.",
        MembershipProviderKind.MySql =>
            "This project uses MySQL Membership. Before startup, apply the single repeatable " +
            "`database/mysql/membership.sql` file shipped by the `Lakona.Game.Clustering.MySql` package, " +
            "then replace the placeholder `LakonaClusterMySql` connection string.",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, null)
    };

    private static string GitAttributesNotes(ClientEngine engine)
    {
        const string dotNetNotes =
            "The root `.gitattributes` normalizes .NET, C#, MSBuild, documentation, " +
            "and deployment files for cross-platform development.";

        return engine switch
        {
            ClientEngine.Unity or ClientEngine.Tuanjie =>
                dotNetNotes + "\n\n" +
                "It also configures UnityYAMLMerge for scenes and prefabs and routes large game assets " +
                "through Git LFS. Configure Git's local `unityyamlmerge` merge driver to point to the " +
                "editor's UnityYAMLMerge executable before relying on semantic scene or prefab merges. " +
                "Install Git LFS before committing LFS-managed assets:\n\n" +
                "```powershell\n" +
                "git lfs install\n" +
                "```",
            ClientEngine.Godot =>
                dotNetNotes + "\n\n" +
                "It also keeps Godot text resources mergeable and routes large or binary game assets " +
                "through Git LFS. Install Git LFS before committing those assets:\n\n" +
                "```powershell\n" +
                "git lfs install\n" +
                "```",
            ClientEngine.Console or ClientEngine.Web => dotNetNotes,
            _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
        };
    }

    private static string EngineDescription(LakonaProjectSpec spec) => spec.ClientEngine switch
    {
        ClientEngine.Unity => $"Unity {ClientEngineVersionText(spec)} client using UI Toolkit",
        ClientEngine.Tuanjie => "Tuanjie client using UI Toolkit",
        ClientEngine.Godot => "Godot C# client",
        ClientEngine.Web => "plain HTML and JavaScript client",
        ClientEngine.Console => ".NET console client for smoke/load flows",
        _ => throw new ArgumentOutOfRangeException(nameof(spec.ClientEngine), spec.ClientEngine, null)
    };

    private static string ClientEngineVersionText(LakonaProjectSpec spec) =>
        spec.ClientEngineVersion is { } version
            ? ProjectOptionText.ToCliValue(version)
            : "n/a";

    private static string ListenerSentence(TransportKind transport) => transport switch
    {
        TransportKind.Kcp => "The server listens on kcp://127.0.0.1:20000 by default.",
        TransportKind.Tcp => "The server listens on tcp://127.0.0.1:20000 by default.",
        TransportKind.WebSocket => "The server listens on ws://127.0.0.1:20000/ws by default.",
        _ => throw new ArgumentOutOfRangeException(nameof(transport), transport, null)
    };

    private static string ClientStartupSentence(ClientEngine engine) => engine switch
    {
        ClientEngine.Unity or ClientEngine.Tuanjie =>
            "Open `Client/` in the editor, open `Assets/Scenes/Game.unity` and enter Play mode. " +
            "Enter a callsign and select **PLAY**. Move with WASD, the arrow keys or a gamepad. " +
            "Open a second client with a different name to test multiplayer.",
        ClientEngine.Godot =>
            "Open `Client/project.godot` in Godot .NET, build the C# project and press F5. " +
            "Enter a callsign and select **PLAY**. Move with WASD. " +
            "Open a second client with a different name to test multiplayer.",
        ClientEngine.Web => "Open http://127.0.0.1:20081/ in two tabs. Choose different callsigns and move with WASD or the arrow keys.",
        ClientEngine.Console =>
            "Run the multiplayer smoke check in a second terminal. It checks that a peer can leave, " +
            "the remaining player keeps getting updates and another player can join.\n\n" +
            "```powershell\ndotnet run --project \"Client/Client.csproj\" -- smoke\n```",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
    };

    private static string ClientNotes(ClientEngine engine) => engine switch
    {
        ClientEngine.Unity or ClientEngine.Tuanjie =>
            "The generated Game scene contains its login and HUD structure in scene/UI Toolkit assets. " +
            "Edit Assets/Input/LakonaInputActions.inputactions to customize movement bindings. " +
            "UI Toolkit draws the arena beneath a compact status bar with Painter2D. NuGetForUnity manages package dependencies.",
        ClientEngine.Godot =>
            "The Game scene and theme are file-backed. Control custom drawing renders gameplay " +
            "without textures, and the project uses SDK-style package references.",
        ClientEngine.Web =>
            "Edit Client/index.html, style.css and main.js and refresh the browser. Keep handwritten code outside the generated SDK files. " +
            "WebSocket uses the web-json-v1 profile with 64-bit integers represented as decimal strings. Deploy Client/ as static files and configure the WebSocket URL in main.js. No npm setup is needed.",
        ClientEngine.Console =>
            "The console client is intended for smoke/load flows and generates no game-engine assets.",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
    };

    private static string ProceduralArtSentence(ClientEngine engine) => engine switch
    {
        ClientEngine.Unity or ClientEngine.Tuanjie =>
            "Unity draws the map, players, monsters, bullets, directions, and health bars from engine primitives. No external art files are included.",
        ClientEngine.Godot =>
            "Godot draws the map, players, monsters, bullets, directions, and health bars from engine primitives. No external art files are included.",
        ClientEngine.Web => "The browser draws the arena with Canvas 2D.",
        ClientEngine.Console =>
            "The headless console client submits movement input and prints smoke/load results without game-engine assets.",
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, null)
    };

    private static string RenderAgentInstructions(string agentName)
    {
        return $$"""
        # {{agentName}} Instructions

        Use [README.md](README.md) as the project guide. Read its build, layout,
        runtime, and configuration sections when relevant to the current task,
        together with applicable scoped instructions. Reuse material already
        read in the current context unless it has changed; read additional
        sections when the task scope expands or context is missing. This also
        applies to reading steps in skills. AGENTS.md and CLAUDE.md carry the
        same instructions; reading either satisfies this entry step.
        """;
    }
}
