# Lakona.Tool Default Experience

`lakona-tool new` creates a playable multiplayer arena. Two players can join
the same world, watch each other move, and try a change to the movement
rules while the server keeps running. The starter puts the shared contracts,
server, Hotfix code, and client in one project so you can follow an input
from the client to the Actor that owns the world and back to both screens.

## Run the Arena

With Lakona.Tool and the .NET 10 SDK installed, create a Web project from
the directory where you keep your projects. The Web starter selects
WebSocket and JSON automatically and needs no game editor.

Project names identify one portable directory entry after trimming outer
whitespace. Unicode and internal spaces are supported. Migrate scripts using
`--name Team/Game` to `--output Team --name Game`. The CLI resolves a
relative parent once from the current working directory. Hub requires a
fully qualified parent and previews the resulting absolute project path.

```bash
lakona-tool new --name Arena --client-engine web
cd Arena
lakona-tool run
```

`lakona-tool run` builds the server solution and runs Server.App in the
foreground. Leave it running. In another terminal, check readiness.

```bash
curl http://127.0.0.1:20080/_lakona/health/ready
```

After HTTP 200, open <http://127.0.0.1:20081/> in two tabs. Enter different
callsigns. Move with WASD or the arrow keys and watch the second tab.
Both clients see the result of the same server simulation.

| Default local address | What to check |
| --- | --- |
| `127.0.0.1:20000` | Client RPC listener. The Web starter connects to `ws://127.0.0.1:20000/ws`. |
| `127.0.0.1:20080` | Management HTTP. `GET /_lakona/health/live` returns HTTP 200 with `{ "status": "ok" }`. `GET /_lakona/health/ready` returns HTTP 503 with [diagnostics](../guardrails.md#interpreting-a-failed-probe) when checks fail. |
| `127.0.0.1:20081` | Local Web preview. Keep private files outside the served `Client/` directory. |

Health and Hotfix admin routes share the loopback management listener.
Both are enabled in the starter. Each has its own enablement and loopback
policy under [Management HTTP](../configuration.md#management-http).

### Change a Rule While Playing

Change `PlayerSpeed` from `5f` to `8f` in `Server/Hotfix/Game/GameRules.cs`.
From the project root in the second terminal, rebuild Hotfix and signal
the running server.

```bash
dotnet build "Server/Hotfix/Server.Hotfix.csproj" -p:LakonaHotfixReload=true
```

The starter sets `Lakona:Hotfix:DebugWatcher=On`. The build writes
`reload.signal` and the host loads the new Hotfix output. Check the server
log for activation, then move again. The world continues from its
existing state. To undo the change, restore `5f` and repeat the command.

A normal build prepares the next startup. Changes to shared contracts or
Actor state in Server.App require a full rebuild and restart. The world
lives in memory and a server restart clears it.

### Choose Another Client

Start interactive creation with `lakona-tool new --name MyGame`. The
interactive CLI and Hub default to KCP and MemoryPack for native clients.
To specify the choices up front, run the following in a fresh directory.

```bash
lakona-tool new --name MyGame --client-engine godot --transport kcp --serializer memorypack
cd MyGame
lakona-tool run
```

Follow the generated `README.md` for editor startup and connection details.
All five clients use the same arena contracts. To keep the Web client and
develop another client beside it, [add a client](#add-a-client-to-an-existing-project)
in the existing project.

## User-Facing Project Shape

| To change | Edit |
| --- | --- |
| RPC services, notifications, DTOs, and named contract IDs | `Shared/Contracts/<Domain>/` |
| Host composition, listener and session settings, Actor state shells, and messages | `Server/App/` |
| Services, rules, Actor behaviors, startup, lifecycle reactions, and timers | `Server/Hotfix/` |
| Input, presentation, and callback handling | `Client/` or a client folder you added |

The starter marks the [Shared project](../hotfix/service-binding.md#generated-binding)
with `LakonaProjectRole=Shared` and references it directly from Server.App.
The `Shared/Contracts/` layout is a convention. Contracts can live in any
compiled shared assembly path and namespace.

The root `README.md` records the chosen options, build and run commands,
a live rule change, project structure, runtime model, client notes,
configuration, tooling, and the bundled [Agent Skills](agent-skills.md).
`AGENTS.md` and `CLAUDE.md` direct agents there first. ProjectSystem
includes the official Skill Pack under `.agents/skills/` in the generation
transaction. Commit that directory with the project. It works without
Node.js or a separate install.

## How the Arena Works

### Login and World Ownership

The generated C# clients create one `Client.Generated.LakonaGameClient`,
call `ConnectAsync`, and use `gameClient.Api.Shared.*`. The generated client
handles `GameClientHello`, callback registration, and the underlying
`RpcClient`. The [Web client](web-client.md) imports `LakonaGameClient`
from the generated JavaScript module.

A login RPC reaches the current `Server/Hotfix` service through a generated
binding. The service calls the pre-created `GameWorldActor`. The Actor owns
all mutable world state, including players, monsters, projectiles, scores,
and respawn times. Its state shell stays in Server.App across rule changes.
Game code must keep this state out of process-wide static fields.

`HotfixStartup.ConfigureActors` registers the fixed world at startup.
Readiness waits for the [Startup Actors](../actor.md#startup-actors) to
activate.

```csharp
[HotfixStartup]
public static class HotfixStartup
{
    [HotfixConfigureActors]
    public static void ConfigureActors(ActorHostBuilder actors)
    {
        actors.RegisterStartup<GameWorldActor, string>(static context => context.Candidates[0]);
    }
}
```

The starter has one eligible node. When scaling out, review the
[affinity policy](../cluster.md#startup-actor-affinity) and host roles
before choosing how to distribute worlds. Sample and generated `CallAsync`
and `PostAsync` calls omit `cancellationToken` by default. Pass it when the
operation needs cancellation.

### Input, Simulation, and Snapshots

1. A new name gets a server-assigned player ID. Unity, Tuanjie, and Godot
   derive a stable color from the ID. The Web page highlights the local
   player. A name already online is rejected.
2. Clients submit directions. An activation-owned `[ActorTimer]` callback
   runs the simulation at 20 Hz, serialized with the Actor's other work.
   The reloadable Behavior handles the tick directly, without a forwarding
   Actor call. It updates movement, automatic fire, player damage, monster
   spawning and pursuit, health, scores, and five-second respawns.
3. The server resolves each player's current game session and pushes a full
   world snapshot. Each snapshot replaces the previous one. The arena
   endpoint leaves `ReliablePush` disabled.
4. A detected disconnect hides the player. The timer pauses after the
   last disconnect and starts on login or resume. A returning offline
   player can reclaim their state by name within the resume window
   (60 seconds by default). Session expiry removes only matching offline
   state. Stopping the activation cancels its timer.

For business notifications that need replay after a reconnect, enable
[Reliable Push](../session.md#reliable-push-and-resume) on the relevant
endpoint. The framework keeps a rolling in-memory history with count and
byte limits. A client resumes from its cursor within the session window.
If the required suffix has fallen out of history, refresh authoritative
state.

### Client Defaults

Creating or adding a Web client exports the SDK immediately. After cloning
or changing Shared, run [`lakona-tool client generate`](web-client.md#regenerate-the-web-sdk)
for editor completion. A normal local Web run also writes the generated
module and declarations and serves the page.

Unity, Tuanjie and Godot draw the arena using engine primitives. At login
the callsign form has its own view. During play a 38-pixel status bar sits
above the battlefield. It shows identity, health or respawn time, and score.
The Console client provides smoke and load flows for the same contracts.
The smoke check verifies that snapshots continue after one of two clients
exits and that a third can still join. Local KCP runs and generated Docker
images enable RPC keepalive to detect silent peers. The README lists the
matching arguments for a published server started directly.

Generated Unity and Tuanjie desktop players start in a resizable
800×600 window. The default is stored in `Client/ProjectSettings/ProjectSettings.asset`
so it applies to player builds without runtime resolution overrides.

Those Unity-compatible clients install the new Input System and use it as their
only active input backend. Their scene contains an `EventSystem` with
`InputSystemUIInputModule` for UI Toolkit. A generated Input Actions asset
defines movement with WASD, arrow-key, and gamepad bindings.

When the controller is disabled, loses focus or pauses, it sends a neutral
direction after any in-flight movement on the current connection. The next
update reads the controls again once the controller is active and focused.
Disconnection clears movement on the server. No input is replayed into a
replacement login.

Unity generation accepts `--client-engine-version 2022|6.0|6.3` and defaults
to `2022`. The selected value controls the complete default package baseline
written to `Client/Packages/manifest.json` and the editor version stream that
dependency restoration accepts. `Client/ProjectSettings/ProjectVersion.txt`
records the exact version and revision of the editor that actually performed
the restore, falling back to the stream default when no restore resolved one.
Tuanjie supports `1.6.7` and Godot supports `4.6`. Console and Web have
no `--client-engine-version`.

New Unity, Tuanjie and Godot arenas capture the selected endpoint at login.
After session establishment the client creates a fresh transport for each
recovery attempt. It pauses input during recovery and samples the current
direction on return. An individual failed input is never replayed and does
not sign the player out. A terminal connection or session state returns the
player to login. Existing user-owned scenes are unchanged.

## Add a Client to an Existing Project

Run `lakona-tool client list` from the directory containing Shared and
Server. It reports names, paths, engines, versions, and diagnostics.
Choose one unused folder name and one of `unity`, `tuanjie`, `godot`,
`console`, or `web`. The engine version and NuGetForUnity source options
are the same as for `new`.

Preview a second client beside `Client/`. The preview checks the project
without writing files, downloading packages, or starting an editor.

```bash
lakona-tool client add --client-engine unity --name UnityProject --dry-run
```

Check the resolved Shared and Server paths. When several Shared projects
are candidates, a direct Server.App reference can disambiguate them.
Unity and Tuanjie need an installed editor for restore and may also need
`Shared/package.json` and `Shared/Shared.asmdef`. The preview shows these
changes. Repeat it if a candidate directory or input changes.

The default `--template minimal` demonstrates connection and disposal.
`--template arena` requires the original starter contracts and a local
starter address. Both templates share the contracts. Port any custom
client logic and UI separately.

### Select a Listener

The preview reads `Lakona:Endpoints` in `Server/App/appsettings.json`.
A Web client needs WebSocket with `web-json-v1`. Native clients use
ordinary JSON or MemoryPack. WebSocket alone does not establish that
two clients use compatible payloads.

| Preview result | Next step |
| --- | --- |
| One compatible listener | Reuse it. `--host` overrides the address used by the client. |
| Several compatible listeners | Choose with `--port`. Narrow the search with `--transport` or `--serializer`. |
| Pending connection | The default command can still write the client. Configure a listener manually or preview `--add-endpoint` before creating it. |

Choose **one** of the following paths for `UnityProject/`.

**Keep the server as it is.** Use this command if a suitable listener
exists or you plan to configure one yourself.

```bash
lakona-tool client add --client-engine unity --name UnityProject
```

**Extend the Web starter.** To connect Unity to the Web project above,
preview and apply the server change. Stop the running server before
starting it again.

```bash
lakona-tool client add --client-engine unity --name UnityProject --add-endpoint --dry-run
lakona-tool client add --client-engine unity --name UnityProject --add-endpoint
lakona-tool run
```

The browser keeps port 20000. The added listener normally uses TCP and
JSON on `127.0.0.1:20001`. Other native clients can share that listener.
Each transport can have only one listener. If a native server already
uses WebSocket with a different profile, plan the change manually before
adding Web. Log in again when switching serializer profiles.

### Check Server Changes and Recovery

Automatic extension requires a recognized single-listener starter with
compatible startup code, framework references, and packages. It copies
the service filters and connection policy and preserves existing package
versions. For custom hosts, review conditional references, custom imports,
and restricted assets. Register the [transport and serializer](../configuration.md#endpoints),
configure the endpoint, and check the package references manually.

The planner checks configured TCP and UDP bindings separately. It includes
application HTTP and, when Health or Admin is enabled, management HTTP.
Check actual port availability, environment overrides, container mappings,
service filters, and Reliable Push before connecting.

The existing clients, Git history, and root ignore rules stay in place.
There is no project migration or registry. After an interruption, inspect
`.client-add-*/recover.txt` and its backups before retrying. `COMMITTED`
means the output is already in place. Verify it and clean up the temporary
directory.

## Server Defaults and Deployment

### Configuration and Derived State

The starter runs gateway services, an in-memory Membership Table, the
Actor Directory, and the game in one process. Distributed deployments use
the same cluster path. Server.App registers the selected client-facing
transport and serializer. The framework owns [cluster RPC](../cluster.md#cluster-rpc-composition)
and the [session control codec](../session.md#handshake-gate).

| Input or convention | Runtime effect |
| --- | --- |
| `Lakona:Node:Id` and `Lakona:Node:Roles` | The starter runs as `dev-1` with role `game`. Node roles and Actor `[NodeRole]` declarations determine eligible hosts. |
| `Lakona:Sessions:ResumeWindowSeconds` | Bounds resumption. `Lakona:Sessions:Cleanup:IntervalSeconds` controls the mandatory bounded cleanup scan. |
| `Lakona:Endpoints[]` | Supplies listener and advertised addresses, endpoint-local `Serializer`, `RpcServices`, and delivery policy. WebSocket adds `Path`. The starter uses `"RpcServices": ["*"]` so new client services are exposed automatically. |
| `Server/Hotfix/Server.Hotfix.csproj` | Local builds produce `Server.Hotfix.dll` under the project's target framework output directory. |
| Omitted `Lakona:Cluster` | Local defaults supply a loopback cluster endpoint and in-memory Membership. Add project-specific Actor hosts in code and select them through configuration. |

The [Actor Directory](../cluster.md#actor-directory) uses virtual partitions.
Consecutive Membership views hand moved ranges to their new owner. Skipped
views require recovery from surviving exact `ActorActivationCatalog`
snapshots. Incomplete recovery leaves the affected range unavailable. It
cannot establish that an Actor is absent.

Keep `appsettings.json` focused on values a developer or operator chooses.
Single-node starters omit component selection. Leave derived advertised
and peer endpoints, Actor host descriptors, route leases, and send timeouts
to the framework. The template excludes identity flags such as
`Hotfix.Enabled` and `Cluster.Enabled`, internal paths and storage selectors
such as `Hotfix.Directory` and `ReliablePush.Outbox`, and topology labels
such as `Node.Profile`. Hotfix and clustering are part of every starter,
so the CLI must keep `--no-hotfix`, `--hotfix false`, `--no-cluster`, and
`--cluster false` out of the creation options.

See [Configuration](../configuration.md) for accepted keys and validation
and [Server Renderers](generation-architecture.md#server-renderers) for
the generated `Program.cs`.

### Compose and External Membership

Select deployment support or Membership storage at generation time.
These are independent interactive examples.

```bash
lakona-tool new --name MyGame --deploy-profile compose
lakona-tool new --name MyGame --membership-provider postgres
```

The Compose profile publishes App and Hotfix in a single-node local
development image. It binds the business listener on all container
interfaces and publishes the port on host loopback, using UDP for KCP
and TCP for TCP or WebSocket. Management HTTP stays private. Local
`dotnet` runs still use loopback. The generated `ops/CLUSTER_OPERATIONS.md`
covers startup, host-port overrides, and external Membership.

Choosing PostgreSQL, Redis, or MySQL adds storage integration. The
deployment environment must prepare [Membership storage](../configuration.md#membership-storage).
To split the game across nodes, configure each node's roles and endpoints
as described in [Cluster](../cluster.md).

## Git and Generated Files

After publishing the project, `lakona-tool new` attempts `git init` and
an initial commit (`"Initial Lakona project"`). It skips initialization
or committing when Git is unavailable, a parent worktree already contains
the project, or the root already has commits. If `user.name` or `user.email`
is missing, the repository is initialized and the commit is left to you.

Git failures, cancellation during Git setup, and cleanup warnings after
publication leave the project in place. Review the CLI or Hub completion
message and finish the outstanding step in that directory.

The root `.gitattributes` uses the .NET server profile. It normalizes C#,
MSBuild, JSON, XML, documentation, PowerShell, shell, and deployment files
to LF and Windows batch files to CRLF. It selects the `csharp` diff driver
and treats signing and certificate files as binary.

- Unity and Tuanjie keep known text-serialized assets on LF, select
  `unityyamlmerge` for scenes and prefabs, and route common source art, media,
  fonts, models, and Unity packages through Git LFS. The generated README
  reminds developers that the repository-local merge-driver configuration must
  point to the selected editor's UnityYAMLMerge executable.
- Godot keeps `.godot`, `.tscn`, `.tres`, scripts, shaders, and configuration
  text-mergeable, while routing common source assets and Godot binary resource
  formats through Git LFS.
- Console and Web keep the .NET server profile without requiring Git LFS.

Generated game-engine README files tell users to run `git lfs install` before
committing LFS-managed assets. The generated starter itself contains no
LFS-managed binary art, so project creation and its optional initial commit do
not depend on Git LFS being installed.

### Interrupting a command

While `new`, `init`, `client add`, `client generate`, `server pack` or
`hotfix pack` is doing work, press Ctrl+C once and wait for cleanup.
Cancellation observed before publication exits with code 130. The tool stops
its active build or Git command and waits for the command and its redirected
output. Publishing a completed project or archive commits the result. For
example, interrupting Git initialization after project creation leaves the
project in place and reports the Git interruption with a successful exit.

A second interrupt allows forced termination and may leave staging files.
The terminal retains its normal interrupt behavior at an interactive prompt
and for `run`.
