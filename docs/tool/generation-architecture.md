# Lakona Project Generation Architecture

Creating a project in [Lakona Hub](lakona-hub.md) and running
`lakona-tool new` with the same choices should produce the same runnable
game. Both `Lakona.Tool` and `Lakona.Hub` pass a `LakonaProjectCreationRequest`
to `ILakonaProjectCreator.CreateAsync`. `Lakona.ProjectSystem` plans the
whole tree, prepares dependencies, publishes the project, and reports
Git status.

For a first run or a live rule change, see [Default Experience](default-experience.md).
Use this page when changing what the tools generate or investigating why a
project failed to publish.

| Change | Start here |
| --- | --- |
| A creation option or default | [Request and specification](#request-and-specification) |
| A generated package reference | [Dependency planning](#dependency-planning) |
| A template or file location | [Path ownership](#path-ownership) |
| A failed restore or partial result | [Publication and failure handling](#publication-and-failure-handling) |
| A client in an existing project | [Existing projects](#existing-projects) |
| Behavior of the generated arena | [Runtime contracts](#runtime-contracts) |

## Pipeline

The [CLI](../../src/Lakona.Tool/Cli/) handles terminal input and
localization. [ProjectSystem](../../src/Lakona.ProjectSystem/) exposes
the creation interface and results. Under its `Generation/` directory,
`Domain/` defines choices and layout, `Planning/` builds and validates
the plan, `Rendering/` contributes content, `Execution/` prepares and
publishes it, and `Infrastructure/` runs Git commands.

```mermaid
flowchart TD
    CLI["CLI parses options and prompts"] --> R["LakonaProjectCreationRequest"]
    Hub["Hub collects form values"] --> R
    R --> C["LakonaProjectCreator"]
    C --> S["ProjectSpecFactory creates LakonaProjectSpec"]
    S --> E{"Unity or Tuanjie?"}
    E -->|Yes| U["Resolve editor and SDK package graph"]
    E -->|No| B["Build and validate GenerationPlan"]
    U --> B
    B --> V{"Editor restore required?"}
    V -->|Yes| A["Restore and verify Assets/Packages"]
    V -->|No| X["GenerationExecutor validates before writing"]
    A --> X
    X --> T["Write project to staging"]
    T --> W{"Web?"}
    W -->|Yes| J["Export Web SDK into staging"]
    W -->|No| P["Move staging to the project root"]
    J --> P
    P --> G["Attempt Git initialization and initial commit"]
    G --> O["Return project path, Git status, and any cleanup notice"]
```

Only `Lakona.ProjectSystem.LakonaProjectCreator` translates an adapter's
creation request into a `LakonaProjectSpec`. `LakonaProjectGenerator` takes
that specification through one `GenerationPlan`. Shared RPC contracts
belong in that plan alongside Server.App, Server.Hotfix, the selected
client, deployment files, guide files, and the complete project Skill Pack.

Keep a single renderer graph. A hidden standalone RPC starter, a two-phase
`Starter -> Augment` pass, or in-place project XML edits during `new` would
give the adapters separate ways to produce the same files. Production code
must keep `Lakona.Tool.RpcStarter` and `Starter*` pipeline model names out
of this path. Remove obsolete template entry points when retiring a recipe.

### Request and Specification

`CliApplication` routes commands and reports usage errors. `NewProjectCommand`
uses `NewProjectOptionParser` to normalize strings and aliases to typed
options. `NewProjectPrompter` fills missing interactive choices. Keep
layout, package references, and rendering in ProjectSystem. Hotfix commands
live under `Cli/Commands/Hotfix/`.

| CLI input | Selection and defaults |
| --- | --- |
| `--name`, `--output` | The name selects a directory under the output path, which defaults to the current directory. |
| `--client-engine unity\|tuanjie\|godot\|console\|web` | Selects one client renderer. |
| `--client-engine-version 2022\|6.0\|6.3` | Unity defaults to `2022`. Tuanjie accepts `1.6.7` and Godot `4.6`. Console and Web reject the option. |
| `--transport tcp\|websocket\|kcp` and `--serializer json\|memorypack` | Native interactive defaults are KCP and MemoryPack. Web fixes these choices to WebSocket and JSON. |
| `--membership-provider memory\|postgres\|redis\|mysql` | Defaults to in-memory Membership. |
| `--nugetforunity-source embedded\|openupm` | CLI `new` defaults to OpenUPM. A creation request constructed directly defaults to embedded. Tuanjie always uses embedded. |
| `--deploy-profile none\|compose` | Defaults to `none`. |

The interactive CLI asks for the project name, engine, Unity version
when applicable, transport, and serializer as needed. For redirected
input supply the name, engine, transport, and serializer. With Web, the
CLI fills both protocol options before checking for missing inputs and
rejects incompatible overrides. `--network-profile`, `single`, and
`realtime` generation paths remain unsupported.

[`ProjectSpecFactory`](../../src/Lakona.ProjectSystem/Generation/Domain/LakonaProjectSpecFactory.cs)
maps the request to domain choices and validates the Web combination.
`ProjectLayout` derives paths and identifiers. Keep name handling there.
The [specification](../../src/Lakona.ProjectSystem/Generation/Domain/LakonaProjectSpec.cs)
separates the chosen `ClientEngineVersion` stream from the exact editor
used for dependency restore. `ClientEditorPath` is a hint. Resolved
`ClientEditorVersion` and `ClientEditorRevision` take precedence over
the stream defaults in the rendered project. The spec also carries the
selected .NET SDK path and resolved Unity packages when available.

### Plan and Validation

`LakonaProjectPlanBuilder` gives common contributors and the selected
client renderer a `GenerationPlanBuilder`. Each `IPlanContributor` adds
`GeneratedFile`, `GeneratedDirectory`, or `GeneratedArchive` entries. Only
the selected client renderer contributes client files. A Godot plan
must exclude Unity `Assets/`, `.meta`, and NuGetForUnity files.

```csharp
internal sealed record GenerationPlan(
    string RootPath,
    IReadOnlyList<GeneratedFile> Files,
    IReadOnlyList<GeneratedDirectory> Directories,
    IReadOnlyList<PlanDiagnostic> Diagnostics,
    IReadOnlyList<GeneratedArchive>? Archives = null);
```

`PlanValidator` records diagnostics during planning. `GenerationExecutor`
validates again and throws `LakonaProjectCreationException` for errors
before the output writer can create its staging directory.

| Diagnostic | Check |
| --- | --- |
| `LAKONA50001` | Duplicate generated file path after slash normalization and case-insensitive comparison. |
| `LAKONA50002` | Rooted or escaping output path. The writer also checks resolved staging and archive paths. |
| `LAKONA50003` | Legacy `Server/Server/` directory. `Server/Server.slnx` is the valid solution path. |
| `LAKONA50004` | Project-local generated RPC glue. The source generator owns those files. |
| `LAKONA50005` | Forbidden starter branding in generated content. The user's project name in the README title is exempt. |
| `LAKONA50006` | Retired `Cluster.Enabled`, `Hotfix.Enabled`, or process-wide Reliable Push switches. |
| `LAKONA50007` | Duplicate generated archive destination. |

## Publication and Failure Handling

### Unity and Tuanjie Restore

1. Locate an editor in the selected major/minor stream. Probe the
   adapter's suggested executable first. An incompatible binary cannot
   qualify through its directory name. Each probe owns a minimal temporary
   project, including the working directory and `-projectPath`. On exit,
   timeout, or cancellation, join the editor and output readers before
   cleanup. A cleanup failure must preserve the detected version or
   caller cancellation.
2. Before rendering, use the selected .NET SDK to resolve direct Unity
   dependencies for `netstandard2.1` in a temporary SDK project. Read the
   resolved package set from `project.assets.json` for `packages.config`
   and retain the selected archive bytes. Stage them in a private feed.
   The generated client keeps its configured public source.
3. After planning, run NuGetForUnity in a temporary source-free editor
   project. Disable `InstallFromCache` there so the local NuGetForUnity
   cache cannot override the feed. Check package identities and versions
   and verify imported assets against the selected archives.
4. Copy the verified `Assets/Packages` tree into staging. Generated
   repositories track that tree so the first editor open after cloning
   can compile without another restore.

The [asset verifier](../../src/Lakona.ProjectSystem/Generation/Execution/UnityPackageAssets.cs)
allows flattened runtime libraries. It checks Lakona DLLs against the
`netstandard2.1` copies in the archives. RPC and MemoryPack analyzers
must retain their import paths, the `RoslynAnalyzer` label, and disabled
player plugin settings. For WebSocket, also verify the Unity bridge
sources, assembly definition, and `LakonaWebSocket.jslib`, including
enabled imports for WebGL and WeixinMiniGame.

An unavailable editor, startup failure, timeout, or incomplete restore
prevents publication. Timeout or cancellation terminates the launched
editor process tree and waits for exit before deleting the temporary
project. If exit cannot be confirmed, report the PID and retained path.

The five Unity clients in this repository use the same SDK resolver, package
catalog, manifest renderer, archive staging and verification. Their
[maintenance script](../../scripts/unity/restore-samples.ps1) builds local
packages and resolves candidate packages in an isolated cache before
running NuGetForUnity.Cli. Open the editor after this step. Only these
samples ignore the restored cache. Their dependency manifests remain tracked.

### Project Publication

`GenerationExecutor` delegates filesystem operations to
`TransactionalOutputWriter`. Preparation of engine dependencies and the Web
export callback belong to the generator. The writer handles paths, text
normalization, archive extraction, copying, and publication.

1. Resolve the target. Reject a nonempty directory. Create a sibling
   staging directory named `.<ProjectName>.tmp-<random>`.
2. Write directories and normalized UTF-8 files. Extract embedded archives
   only under staging. Reject path traversal before writing or extracting.
   Copy any verified Unity package snapshot.
3. For Web, run the [SDK exporter](#web-client) against the staged Shared
   project. Remove temporary build output created for the export.
4. Check cancellation. If the target was empty at the initial check,
   remove it non-recursively. A file added concurrently prevents removal.
   Move the complete staging directory to the final path. On Windows the
   writer retries a blocked rename for up to two seconds while the target
   path stays free. A concurrent creator keeps its target.
5. On failure before publication, clean up staging. If cleanup also fails,
   report both errors. An initially empty directory may already have been
   removed when the move fails.

### Git After Publication

`GitInitializer` attempts initialization and an initial commit only after
the final move. `IGitCommandRunner` isolates Git execution. Git failure or
cancellation at this point leaves a usable project. Retry just the unfinished
[Git step](default-experience.md#git-and-generated-files) inside that root.
`LakonaProjectGenerator` returns a `LakonaProjectGenerationResult`. The
creator maps it to `LakonaProjectCreationResult` with the root path, Git
status and reason, and any cleanup notice.

## Dependency Planning

`DependencyPlanner` selects package references by `ProjectTarget`.
`PackageCatalog` combines MSBuild-derived Lakona versions and typed
external versions. Changes to versions that reach generated projects
follow the [Package Version Graph Guard](package-version-graph.md).
Keep direct tests for each row of the matrix.

| Target | Dependencies | Conditions |
| --- | --- | --- |
| `Shared` | `Lakona.Rpc.Core`, `MemoryPack`, `MemoryPack.Generator` | Web adds `System.Text.Json` for attributes on both Shared targets. |
| `ServerApp` | `Lakona.Game.Server`, `Microsoft.Extensions.Logging.Console`, `MemoryPack`, `MemoryPack.Generator`, selected endpoint transport and serializer | Web adds a private `Lakona.Game.Web` reference. External Membership adds the selected provider package. |
| `UnityClient` | Physical NuGetForUnity packages for `Lakona.Rpc.Core`, `Lakona.Rpc.Client`, `Lakona.Game.Client`, `Lakona.Game.Abstractions`, selected transport and serializer, `Microsoft.Extensions.Logging.Console`, `MemoryPack`, and its generator | Include the SDK-resolved transitive set. MemoryPack clients also need a `System.Text.Json` baseline for logging. |
| `GodotClient` | `Lakona.Game.Client`, selected transport and serializer, `Microsoft.Extensions.Logging.Console` | Use the local Godot SDK NuGet source when detected. |
| `MinimalClient` | Same managed dependency set as `GodotClient` | Used for a minimal Console client added to an existing project. |
| `ConsoleClient` | Managed client dependencies plus `Lakona.Game.LoadTesting` | The arena client supplies game-specific smoke and load flows. |

### Package Ownership

- `Lakona.Rpc.Core` carries its matching RPC analyzer. Generated projects
  never select a separate analyzer version. Shared always uses MemoryPack
  source generation because its contracts may cross an Actor boundary
  even when the client uses JSON. Server.App generates serializers for
  its own stable Actor DTOs.
- `Lakona.Game.Server` brings in the RPC server, cluster TCP transport,
  and cluster MemoryPack serializer transitively. The app registers the
  selected client-facing transport and serializer under names that match
  the endpoint configuration.
- `ServerHotfix` has no separate dependency plan. Its project references
  Shared and Server.App. Hotfix authoring and compiler-interface types
  come from `Lakona.Game.Server` through Server.App. The package bundles
  its compiler extension and supplies `CompilerVisibleProperty` wiring
  through `buildTransitive` assets. Generated projects set the applicable
  role values.
- Unity and Tuanjie use NuGetForUnity. The direct references come from
  the planner. The SDK resolves transitive versions for the chosen
  transport and serializer. Godot and Console rely on SDK-style
  `PackageReference` resolution. They inherit RPC client, core, and
  game abstractions through `Lakona.Game.Client`.
- Web consumes generated JavaScript and declarations. Its generator runs
  in the exporter and optionally in Server.App. The browser project has
  no separate .NET client package target.

## Rendering Boundaries

### Generated Project Layout

The client engine selects the contents of `Client/`. Deployment files
appear only with Compose. The SDK exporter supplies Web outputs before
publication.

```txt
MyGame/
  .gitattributes
  .gitignore
  README.md
  AGENTS.md
  CLAUDE.md
  .agents/
    skills/
      lakona-*/
  Shared/
    Shared.csproj
    Directory.Build.props
    Shared.asmdef      (Unity and Tuanjie)
    package.json       (Unity and Tuanjie)
    Contracts/
  Server/
    Dockerfile        (Compose)
    BuildTag.props
    Server.slnx
    App/
      Server.App.csproj
      Program.cs
      appsettings.json
      Game/
    Hotfix/
      Server.Hotfix.csproj
      Lakona.Hotfix.targets
      HotfixStartup.cs
      Game/
  Client/
    ...
  ops/                (Compose)
  docker-compose.cluster.yml  (Compose)
  .dockerignore       (Compose)
  .env.cluster.example (Compose)
```

### Path Ownership

Renderers take a specification and pure helpers and emit paths relative
to the project root. They must never write to disk or read another
renderer's output. If two features affect one file, pass typed inputs
to its owner. Keep `File.WriteAllText`, `Directory.CreateDirectory`, and
`XDocument.Load` out of renderers.

| Path Prefix | Owner |
| --- | --- |
| `.gitignore`, `.gitattributes` | `GitRenderer` |
| `Shared/**` | `SharedProjectRenderer` and `SharedContractsRenderer` |
| `Server/BuildTag.props` | `ServerAppRenderer` |
| `Server/Server.slnx` | `ServerAppRenderer` |
| `Server/App/**` except `WebPreview.cs` | `ServerAppRenderer` |
| `Server/Hotfix/**` | `HotfixRenderer` |
| `Client/**` for Unity/Tuanjie | `UnityClientRenderer` |
| `Client/**` for Godot | `GodotClientRenderer` |
| `Client/**` for Console | `ConsoleClientRenderer` |
| Web page sources under `Client/` and `Server/App/WebPreview.cs` | `WebClientRenderer` |
| `Client/lakona.js` and `Client/lakona.d.ts` before Web publication | `LakonaWebSdkGenerator` |
| `.dockerignore`, `docker-compose.cluster.yml`, `.env.cluster.example`, `ops/**`, `Server/Dockerfile` | `OperationsRenderer` |
| `.agents/skills/**` | `AgentSkillsRenderer` |
| `README.md`, `AGENTS.md`, `CLAUDE.md` | `GeneratedProjectGuideRenderer` |

### Shared Renderer

`SharedProjectRenderer` emits `Shared/Shared.csproj` and
`Shared/Directory.Build.props`. Only Unity and Tuanjie also need
`Shared/Shared.asmdef` and `Shared/package.json`. `SharedContractsRenderer`
owns `Shared/Contracts/**`. Keep Unity-facing shared source compatible
with C# 9. Generate MemoryPack code for shared contracts once in Shared.

### Server Renderers

`ServerAppRenderer` owns the stable host, including `Server/Server.slnx`,
`Server/BuildTag.props`, `Server/App/Server.App.csproj`,
`Server/App/Program.cs`,
`appsettings.json`, Actor state shells, messages, and orchestration.
`Server.slnx` exposes the build tag in `Solution Items`. Both projects
import this [deployment compatibility setting](../deployment.md#package-identity).

The [Shared project role](../hotfix/service-binding.md#generated-binding)
identifies the contract source. Keep `Program.cs` a thin call to
`LakonaGameServer.RunAsync`. The following KCP and MemoryPack example
uses local Membership.

```csharp
using Lakona.Game.Server.Hosting;
using Lakona.Rpc.Serializer.MemoryPack;
using Lakona.Rpc.Transport.Kcp;
using Microsoft.Extensions.Logging;

return await LakonaGameServer.RunAsync(args, static server => server
    .ConfigureLogging(static logging => logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    }))
    .RegisterEndpointTransport("kcp", static endpoint =>
        new KcpConnectionAcceptor(endpoint.Port, endpoint.Host))
    .RegisterEndpointSerializer("memorypack", static () => new MemoryPackRpcSerializer()));
```

An external Membership choice adds its service registration. Web adds
the preview and export hooks. Keep low-level `RpcServerHostBuilder`
setup, business service registration, and Actor registration out of this
composition root.

`HotfixRenderer` emits `Server/Hotfix/Server.Hotfix.csproj`,
`Lakona.Hotfix.targets`, `HotfixStartup.cs`, and the service, session
lifecycle, Behavior, and rule files under `Game/`. Server.Hotfix references
`Server.App.csproj`. Server.App must never take a compile dependency on
Server.Hotfix.

### Configuration Contract

Keep `Server/App/appsettings.json` limited to source values. The
[configuration reference](../configuration.md) owns exact keys,
environment overrides, defaults, and validation.

| Area | Generated behavior |
| --- | --- |
| Node and sessions | Set the local node ID and roles, resume window, and logging defaults. Omit component selection for the single-node starter. |
| Cluster | In-memory Membership can omit `Lakona:Cluster`. External providers add a cluster endpoint, provider, and named connection string. `--serializer` has no effect on [cluster RPC](../cluster.md#cluster-rpc-composition) or [control messages](../session.md#handshake-gate). |
| Client endpoint | Emit one listener with the chosen `Serializer` and `"RpcServices": ["*"]`. Add `Path` only for WebSocket. Exclude endpoint `Name` and `Lakona:Cluster:Services`. |
| Snapshot delivery | Emit `"ReliablePush": false`. The arena uses replaceable snapshots. Hand-authored endpoints also default to best effort. Reliable endpoints have bounded replay. Store events in application storage when each one must survive a replay gap. |
| Management | Bind `Lakona:Management:Http` to loopback. Enable health and Hotfix admin routes with independent enablement and loopback policies. |
| Hotfix | Set `Lakona:Hotfix:DebugWatcher=On`. [Signal a development reload](default-experience.md#change-a-rule-while-playing) with `-p:LakonaHotfixReload=true`. Ordinary builds omit `reload.signal`. The [full package](../deployment.md#full-package-layout) selects versioned loading in staging. |

Keep derived values in the runtime and its diagnostics. In addition to
the rejected enablement switches, exclude `Node.Profile`,
`Hotfix.Directory`, `ReliablePush.Outbox`, `Services`, and `Bootstrap`
from default local configuration.

### Web Client

`WebClientRenderer` supplies public HTML, CSS, JavaScript, and the local
preview helper. `ServerAppRenderer` registers WebSocket with `web-json-v1`.
The template and generated SDK have separate owners.

- For creation and addition, `LakonaWebSdkGenerator` builds a temporary
  .NET exporter with a direct Shared reference before publication. It
  uses the host's literal `Lakona.Game.Web` version if declared, falling
  back to the package catalog. Only the exporter's compilation excludes
  the C# RPC analyzer. It works even if Server.App has no Web support.
- [Explicit regeneration](web-client.md#regenerate-the-web-sdk) builds
  once and stages the selected outputs through `ClientFileTransaction`.
  Each generated file has its own checksum. Replacing unknown or edited
  output requires explicit approval for one named client.
- The Web package embeds the client in Server.App at compile time.
  Local startup and explicit export write the SDK to the destination.
  Git ignores `lakona.js` and `lakona.d.ts`.

### C# Client Generation

C# client projects rely on their `Lakona.Game.Client` reference to enable RPC and
Game client source generation. Renderers must not emit
`LakonaRpcGenerateClient` or `LakonaGameGenerateClient` opt-in properties or
assembly marker files. The default generated namespace is `Client.Generated`.

The arena clients pass an `ILoggerFactory` to `LakonaGameClientOptions`.
The default is a static console factory. In Unity builds with
`(UNITY_WEBGL || UNITY_MINIGAME) && !UNITY_EDITOR`, use
`NullLoggerFactory.Instance`. Replace the provider in the composition
root when adopting an engine, structured, or application-specific logger.

The generated server selects its Console provider through
`LakonaGameServerBuilder.ConfigureLogging`. `Lakona.Game.Server` passes
the root factory to inbound RPC hosts and outbound cluster clients.
`Lakona.Rpc.Client` and `Lakona.Rpc.Server` use a null logger without
a factory. Provider selection and lifetime follow [Logging](../logging.md).

### Unity and Tuanjie

`UnityClientRenderer` combines the selected editor baseline with the
Lakona packages and arena assets. Every Unity-compatible plan includes
its own editor settings, package manifest, and playable scene.

- `Client/Packages/manifest.json`
- the complete version-specific Unity new-project package baseline for Unity
  `2022`, `6.0`, or `6.3`
- the complete Tuanjie new-project package baseline for Tuanjie clients,
  including Codely Bridge, Tuanjie Version Control, Engineering tools,
  TextMeshPro, Timeline, Visual Scripting, Infinity, and its default built-in
  modules
- `Client/ProjectSettings/ProjectVersion.txt`
- `Client/ProjectSettings/ProjectSettings.asset`, including the default 800×600
  windowed, resizable desktop player configuration and the new Input System as
  the sole active input backend
- `Client/Assets/packages.config`
- `Client/Assets/NuGet.config`
- a file-backed Input Actions asset for gameplay movement
- arena login, input, snapshot, and procedural rendering scripts
- UXML, USS, PanelSettings, scene files, meta files
- NuGet package import guard

The generated scene owns an `EventSystem` with `InputSystemUIInputModule` so UI
Toolkit pointer, keyboard, and text-field input is functional without the
legacy Input Manager. Gameplay code reads the generated `Player/Move` action.
It must not fall back to `UnityEngine.Input` or use `Active Input Handling = Both`.

Follow the [Unity engineering rules](../contributing/engineering.md).
Keep scripts compatible with C# 9. Exclude `System.Reflection.Emit`,
runtime code generation, and checked-in generated RPC client source.

Unity imports each plugin through a single compatibility model. Lakona
packages must remain multi-targeted for SDK clients. Apply these rules
on the Unity side to choose one compatible plugin for each assembly.

- `Client/Assets/packages.config` declares `targetFramework="netstandard2.1"`
  for every NuGetForUnity package entry. This guides NuGet dependency
  resolution. Enforce plugin compatibility separately.
- `Client/Assets/Editor/LakonaGameNuGetPackageImportGuard.cs` enforces
  `Assets/Packages/**` plugin compatibility after NuGet restore or import.
- Analyzer and generator DLLs must be disabled as Unity plugins.
- Runtime DLLs under incompatible TFM roots such as `lib/net10.0/`,
  `lib/net9.0/`, `lib/net8.0/`, `lib/net7.0/`, `lib/net6.0/`, `lib/net472/`,
  `lib/net48/`, and `lib/net481/` must be disabled for Any Platform, Editor,
  and explicit platform targets.
- Runtime DLLs under `lib/netstandard2.1/` are the preferred enabled Unity
  plugin set. `lib/netstandard2.0/` is enabled only when the same package does
  not contain a `netstandard2.1` sibling for that assembly. Shadowed
  `netstandard2.0` DLLs must be disabled.

This policy is a Unity consumption boundary only. Godot and Console clients
continue to use SDK-style `PackageReference` resolution and the modern TFMs
selected by their project files.

### Godot

`GodotClientRenderer` emits the Godot project and its scene assets.

- `Client/project.godot`
- `Client/Client.csproj`
- `Client/NuGet.config` when local Godot SDK packages are used
- `Client/Game.tscn`
- `Client/Theme/LakonaTheme.tres`
- arena login, input, snapshot, and procedural drawing scripts

Godot starts in a resizable 800×600 window. Its file-backed scene uses
a full-rect `Control` root so UI anchors resolve against the viewport.
Theme variations declare `base_type` so controls resolve arena styles.
Keep UI in the scene and theme files. The default scene must never
construct it through C# `BuildUi` methods.

The optional engine layout test uses `LAKONA_TEST_GODOT_EXECUTABLE`
(the console executable on Windows) to check colors and bounds at
different window sizes without a server.

The generated Godot `GameScene` also owns the `LAKONA_GODOT_SMOKE` headless
verification hook. That hook must exercise the current default arena contract by
connecting and logging in, emit `Arena smoke ok:` only after login succeeds, and
terminate Godot with a non-zero exit code when connection or login fails. CI must
not depend on smoke behavior in unrelated scenes.

### Scene Lifetime and Presentation

The generated arena's `WorldSnapshot` is a complete state replacement with a
monotonically increasing tick. Unity, Tuanjie, and Godot clients atomically
retain only the newest snapshot awaiting the scene thread, and the scene
consumes at most one snapshot per frame. Older pending snapshots are
superseded. Events that require individual observation need a distinct
notification contract.

The scene owns its client from creation, including connection and login waits.
Snapshots and gameplay input are processed only after login completes. Scene
exit invalidates the connection identity before canceling and disposing it.
Asynchronous cleanup observes and reports disposal failures. Login and input
continuations, including error and finalization paths, may change scene/UI
state only while they still belong to the current live connection. A late
result must neither reactivate an exited scene nor dispose a replacement
client. The Godot headless smoke path follows the same ownership rule.

Unity, Tuanjie and Godot use a separate login view with a callsign field,
a play button and a procedural illustration that hides on narrow windows.
During play, a 38-pixel status bar reserves its own row above the arena.
It shows player identity when space permits, health or respawn time and
score. The camera uses the remaining rectangle and leaves space for the
local marker at the world boundary. The login form and preview are hidden.

During gameplay, both engine renderers anchor the one-world-unit ground grid
and arena rings to world coordinates through the same camera transform as
entities. Grid spacing scales with the viewport. Grid phase and arena markings
follow the clamped camera, so moving players have a stable ground reference.
The disconnected login preview retains its screen-space decorative background.
Use engine drawing primitives and generated runtime textures for Unity
and Godot. Default projects ship without external art assets.

### Console

`ConsoleClientRenderer` emits a lightweight SDK-style .NET client.

- `Client/Client.csproj`
- `Client/Program.cs`
- `Client/ClientRuntime/**`
- `Client/LoadScenarios/**`

The generated Console client is a headless operations and load-test client. It
must not emit Unity assets, Godot scenes, or NuGetForUnity files. Its `smoke`
command checks snapshot delivery with two connected clients, disposes one,
then checks that the observer sees the departure in a later snapshot and sees a new arrival.

### Operations and Project Guidance

`OperationsRenderer` runs only for `DeploymentProfile.Compose`. Its image
publishes App and Hotfix with their runtime dependencies from clean source.
Host `bin/` and `obj/` must never supply missing deployment artifacts. Map
the selected protocol and override only the business listener. Keep
management HTTP private and local-run defaults intact. One port variable
controls both the listener and the published port because KCP handshake
responses include that port.

`GitRenderer` always supplies the .NET server profile for line endings,
C# diffs, MSBuild and configuration text, and binary files. Unity and
Tuanjie add text serialization, UnityYAMLMerge, and asset LFS rules.
Godot adds text and binary resource rules. Console and Web use the server
profile alone.

UnityYAMLMerge is assigned only to `.unity` and `.prefab`, the formats for
which the engine documents semantic merge support. Potentially binary
`.asset` files are not forced to text. LFS rules are deterministic generation
output and do not depend on whether Git LFS happens to be installed on the
machine running Tool or Hub.

`GeneratedProjectGuideRenderer` owns `README.md`, `AGENTS.md`, and
`CLAUDE.md`. Keep the [editing guide](default-experience.md#user-facing-project-shape)
consistent with the emitted files. `AgentSkillsRenderer` includes the
complete public [Skill Pack](agent-skills.md) under `.agents/skills/`
in the same transaction as the project.

The generated README starts with `lakona-tool run`, the equivalent SDK
commands, readiness, client startup and a repeatable Hotfix edit. The CLI
runs the solution build from the inspected server directory and starts the
App in the foreground only after a successful build.

The generated options table describes only options effective for the selected
client engine. In particular, the NuGetForUnity source appears for Unity and
Tuanjie projects and is omitted from Godot, Console and Web guidance.

## Runtime Contracts

### From Login to a Snapshot

```txt
client login RPC
  -> framework/source-generated hotfix-backed service binding
  -> current Server.Hotfix GameService
  -> pre-created GameWorldActor state shell
  -> current Server.Hotfix GameWorldBehavior inside the actor turn
  -> periodic authoritative world simulation
  -> server-pushed world snapshots resolved from each current Game Session
```

A generated [Hotfix binding](../hotfix/service-binding.md#generated-binding)
dispatches to the current service implementation. Already-connected
clients use new service logic on their next RPC after successful reload.
Keep orchestration in `Server.Hotfix` services and Actor logic in the
corresponding one-to-one Behavior classes. The stable `GameWorldActor`
owns the mailbox and mutable player, monster, bullet, health, score,
respawn, and simulation state. This state lives in memory, survives rule
reloads, and is lost on server restart. Process-wide static fields cannot
own the world.

### Startup and Placement

`HotfixStartup.ConfigureActors` declares Startup Actor groups through
`RegisterStartup<TActor, TKey>()` or its selector overload. The arena
uses the [fixed world registration](default-experience.md#login-and-world-ownership).
When splitting a project into multiple processes, `Lakona:Node:Roles` and
`[NodeRole]` on stable Actor types determine which nodes can host them.
[Hotfix Components](../hotfix/components.md) can also use `[NodeRole]` to
filter resource registration and activation. Unmarked components run
on every node.

Generated `ActorAccess` is the business-facing [Actor API](../actor.md).

| Selector | Responsibility |
| --- | --- |
| `Route` | Reach an existing logical Actor through the Directory. |
| `Local` | Reach a current-process activation after proving ownership. |
| `Place` | Provision through cluster-aware `CreateAsync` or `EnsureAsync`. |
| `Startup` | Reach an Actor owned by a registered startup group. |

The generated facade owns no lifecycle state machine. `Place` returns
the framework's `ActorPlacement<TActor, TKey>`, which delegates to
`IActorPlacementService`. The selected process uses `ActorActivationCatalog`
as the transaction owner. Templates must exclude direct Catalog access,
`SpawnAsync`, `DestroyAsync`, Directory mutation, call-triggered creation,
and any parallel creation path outside the generated placement APIs and
the method marked `[HotfixConfigureActors]`.

### Game Rules and Session Identity

- **Input.** Accept direction only. If either component is NaN or infinite,
  ignore the entire input and preserve the previous movement and facing.
  Normalize finite vectors longer than one using double-precision
  intermediates so even extreme finite float values cannot overflow
  the length calculation. Zero input stops movement and preserves facing.
- **Simulation.** Start the 20 Hz Actor timer on login or resume. Stop
  on the last disconnect and ignore callbacks from older timers. The
  server computes movement, automatic firing, monster spawning and
  pursuit, collision damage, PvP and PvE scores, death, and five-second
  respawns. Tune these in `Server/Hotfix/Game/GameRules.cs`.
- **Identity.** Reject online duplicate names. An offline player can
  reclaim the name and state until the matching session expires. Check
  the session owner and ID on expiry so an old session cannot remove a
  returning player. Unity, Tuanjie, and Godot derive player colors from
  a stable FNV-1a hash of the assigned ID.
- **Delivery.** Omit disconnected players from subsequent snapshots.
  Resolve a callback proxy at send time for each online player's current
  `GameSessionKey`. Never cache the proxy in Actor or session state.
- **Silent peers.** The generated KCP run arguments and Docker defaults
  enable RPC keepalive after two seconds of inbound inactivity.
  An unanswered probe disconnects the peer after five seconds. Pass
  the same arguments when launching a published executable directly.

## Existing Projects

### Inspect and Add a Client

`client list` and Hub share `LakonaProjectInspector`. Its plural result
lists immediate client roots. The original singular properties remain
available to single-client consumers. Inspection runs without MSBuild,
editor startup or project-owned scripts.

Both front ends pass a `LakonaClientAddRequest` to `LakonaClientAdder`.
Planning checks the target name and current files, resolves a compatible
listener or reports a pending connection, and lists changes to Shared
and Server.
See [listener selection](default-experience.md#select-a-listener).
Existing clients and the repository root's Git files are outside the
write set. Changes to other projects require explicit endpoint opt-in,
except for missing Unity package metadata in Shared.

`AdditionalClientRenderer` writes the selected arena or minimal template
with client-local Git files. Execution reuses the package planner,
client renderers, editor restore, and transactional writer under staging.
At publication the internal `Client/` directory takes the requested name.
For Web, export the SDK before publishing the added client.

A project lock serializes publication. `ClientFileTransaction` rechecks
preview inputs before modifying files. Multiple changes cannot publish
atomically. On failure the writer rolls back completed changes in reverse
order. After an interruption inspect `.client-add-*/recover.txt` and
the listed backups against the working tree. A `COMMITTED` entry means
the output is already in place. This flow requires neither persistent
metadata nor Git initialization.

### Package Upgrades

`new` creates a complete tree from a plan. Tool and Hub expose no general
`sync` or `upgrade` command. For agent-assisted upgrades read the project's
actual package declarations, make project-specific edits, review the
source-control diff, and validate affected builds or editors. Avoid a
generic XML merger, hidden upgrade metadata, or a parallel package
manager. Revisit a built-in upgrade interface only for recurring failures
that assisted maintenance cannot handle reliably or a concrete need for
unattended automation.

### Packaging Boundary

`lakona-tool server pack --runtime linux-x64` and `lakona-tool hotfix pack`
use the same `ILakonaProjectPackager` as Hub. Generation owns the shared
`Server/BuildTag.props` and its imports. The packaging implementation
owns the v1 Hotfix package format. Tool supports local node operations.
Remote deployment and multi-node orchestration stay with operators.

The complete BuildTag, automatic version, artifact naming, layout,
installation, activation, rollback, and multi-node rollout contract is defined
by [Packaging and Deployment](../deployment.md).

## Regression Checks

For creation changes, keep adapter tests in `tests/Lakona.Tool.Tests`
focused on parsing, prompts, presentation, and delegation to
`ILakonaProjectCreator`. `tests/Lakona.ProjectSystem.Tests` exercises
the public facade and internal pipeline.

| Area | What to verify |
| --- | --- |
| Inputs and dependencies | Spec defaults, effective versions, and the package matrix for every target. |
| Plan and publication | Duplicate and forbidden paths, content diagnostics, failure before publication, transactional rollback, concurrent output creation, and Git outcomes. |
| Server | Compact `appsettings.json`, delegation to `LakonaGameServer.RunAsync`, and Compose using `Server/App/Server.App.csproj`. |
| Unity and Tuanjie | Package metadata, the import guard, and plugin policy checks for forbidden TFMs and shadowed `netstandard2.0` plugin metas. |
| Godot | File-backed `.tscn` and `.tres` output and scene ownership. |
| Web and added clients | SDK output and receipts, preservation of existing files, preview revalidation, and rollback. |
| Template scans | No project-local generated RPC glue, retired starter branding, or unreachable client template entry points. |

Use these source scans to locate retired paths or recipes. Check hits
against the surrounding code, including negative tests.

```powershell
rg "RpcStarter|StarterTemplate|StarterPaths|AugmentProjectWithLakonaGame" src/Lakona.ProjectSystem tests/Lakona.ProjectSystem.Tests src/Lakona.Tool tests/Lakona.Tool.Tests
rg "Server/Server/|Server\\\\Server\\\\|network-profile|realtime|single" src/Lakona.ProjectSystem tests/Lakona.ProjectSystem.Tests src/Lakona.Tool tests/Lakona.Tool.Tests
```

Match the nested directory `Server/Server/` precisely. The valid solution
filename is `Server/Server.slnx`.

Select affected ProjectSystem and Tool adapter checks according to
[Validation Scope And Completion](../contributing/testing.md#validation-scope-and-completion).
When repository-wide validation is required, use the
[repository test entry point](../contributing/testing.md#repository-test-entry-point).
Do not run a separate solution build or repeat project tests already covered
by a successful run unless new changes, failures, or unresolved risk justify it.
