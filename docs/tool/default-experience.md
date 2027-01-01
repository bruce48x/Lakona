# Lakona.Tool Default Experience

## Purpose

`lakona-tool new` should create a runnable Lakona.Game application, not a set of optional framework modules for the user to assemble.

The generated project must present Lakona.Game's core identity clearly:

- cluster-aware node runtime
- hotfixable business rules
- server-pushed full world snapshots

These capabilities are part of the default application model. The tool should reduce user-facing configuration and expose only values that are both understandable and likely to vary between machines or deployments.

## Browser projects

Project names identify one portable directory entry after trimming outer
whitespace. Unicode and internal spaces are supported. Migrate scripts using
`--name Team/Game` to `--output Team --name Game`. The CLI resolves a
relative parent once from the current working directory. Hub requires a
fully qualified parent and previews the resulting absolute project path.

`lakona-tool new --name Arena --client-engine web` selects WebSocket and JSON
without additional prompts. The [Web client](web-client.md) runs the same
arena in an HTML page with no engine installation. Creating or adding a
Web client exports the SDK immediately. Run [`lakona-tool client generate`](web-client.md#regenerate-the-web-sdk)
after cloning or editing Shared. A normal local run
materializes the generated module and declarations and serves the page on
http://127.0.0.1:20081/.

## Add a client to an existing project

Run these commands from the directory containing Shared and Server.

```bash
lakona-tool client list
lakona-tool client add --client-engine unity --name UnityProject --dry-run
lakona-tool client add --client-engine unity --name UnityProject
```

The last command creates `UnityProject/` next to `Client/`. Choose one
unused folder name. The original project, Git history, root ignore rules
and existing clients stay in place. No migration or project registry is
required. The list includes client names, paths, engines, versions and
available diagnostics.

Choose `unity`, `tuanjie`, `godot`, `console` or `web`. Engine version and
NuGetForUnity source use the same options as `new`. Unity and Tuanjie need
an installed editor for dependency restoration and may need new
`Shared/package.json` and `Shared/Shared.asmdef` files. Preview shows these
files without writing, downloading packages or starting the editor.

The default `--template minimal` demonstrates connection and disposal.
Use `--template arena` only with the unmodified starter contracts and
local starter address. Both templates share the existing contracts.
Game logic and UI changes need to be ported separately.

Review the resolved Shared and Server paths before adding a client.
If a candidate directory or an input changes, preview again. A direct
reference in Server.App can resolve multiple Shared candidates. After an
interruption, inspect `.client-add-*/recover.txt` and its backups before
retrying. A `COMMITTED` entry means the output is already in place.
Verify the result and clean up its temporary directory.

### Select a listener

The preview reads `Lakona:Endpoints` from App's `appsettings.json`.
Use `--port` to choose among compatible listeners, `--host` to override
the client address, and `--transport` or `--serializer` to narrow the
selection. Check service filters, reliable push, environment overrides,
port availability and container mappings before connecting. The planner
checks configured TCP and UDP bindings separately, including HTTP and
management when either Health or Admin is enabled. Automatic extension
requires a standard host with unambiguous framework and package references.
Review conditional references, custom imports and restricted assets manually.

Web uses WebSocket with `web-json-v1`. A native client needs ordinary
JSON or MemoryPack. With no matching listener the default command creates
a client with a pending connection and leaves the server untouched.
To extend a standard Web starter, use the following **instead of** the
last command above. Review with `--dry-run` first if desired.

```bash
lakona-tool client add --client-engine unity --name UnityProject --add-endpoint
lakona-tool run
```

This keeps the browser on port 20000 and normally adds TCP with JSON on
127.0.0.1 port 20001. Stop any running server before restarting it.
Additional native clients can reuse this listener. Each transport can
have only one listener. If a native server already uses WebSocket with
another profile, plan the server change manually before adding Web.

Automatic server edits require a recognized single-listener starter
with compatible packages and startup code. The tool copies the existing
service filters and connection policy. For custom hosts, register the
desired [transport and serializer](../configuration.md), update the
listener configuration and review package references yourself.
Existing package versions are preserved. Log in again when changing
serializer profiles.

## Default Application Model

Every generated project includes:

- a server host
- a hotfix project
- a shared contract/state project
- a client project
- a default one-node cluster topology for local development
- endpoint-specific callback delivery
- default HTTP health endpoints that expose liveness and readiness

The default local topology is one process running an in-memory Membership Table
plus a single-node Actor Directory, gateway services, and a
`Lakona:Cluster` endpoint. Project/game Actor hosts can be added by project code
and selected with configuration. Single-process and distributed deployments use
the same cluster path. Multi-node deployments select PostgreSQL, Redis, or MySQL
Membership and use storage owned and prepared by the deployment environment.

## Configuration Principle

The canonical configuration model is defined in
[Configuration](../configuration.md). The exact generated `Program.cs` shape
is maintained with its renderer contract in
[Generation Architecture](./generation-architecture.md#server-renderers).
Generated projects should use `Lakona:Node:Id`,
`Lakona:Sessions:ResumeWindowSeconds`, and
`Lakona:Endpoints[]` with endpoint-local `Serializer` and `RpcServices`.
The starter endpoint uses `"RpcServices": ["*"]` so adding a client RPC
service needs no additional endpoint configuration. The starter marks the
[Shared contract project](../hotfix/service-binding.md#generated-binding)
with `LakonaProjectRole=Shared` and references it directly from Server.App.
Startup remains a thin composition root. The generator writes the selected
client-facing transport and serializer registrations; users do not assemble
unrelated framework services or select a cluster RPC stack.

Single-node starter projects omit component selection. Startup Actor groups
are declared in `HotfixStartup.ConfigureActors`, and readiness waits for their
activation. Multi-node deployments use `Lakona:Node:Roles` and Actor `[NodeRole]` declarations to decide which
Actor kinds each node can host.

The generated `appsettings.json` should contain only source values the user can understand and may reasonably change.

It should not contain:

- framework identity flags such as `Hotfix.Enabled` or `Cluster.Enabled`
- implementation paths such as `Hotfix.Directory`
- internal storage selectors such as `ReliablePush.Outbox`
- topology abstractions such as `Node.Profile`
- derived cluster values such as advertised endpoints, peer endpoints, actor host descriptors, route lease seconds, or send timeout milliseconds

Reliable Push is endpoint-local and disabled unless explicitly enabled.
The arena endpoint sends replaceable full snapshots and leaves it disabled.
Choose an endpoint with Reliable Push enabled for business callbacks that
require replay across reconnects. Generated WebSocket endpoints add their required
path. The exact key shapes, defaults, and validation rules belong to
[Configuration](../configuration.md).

Generated projects may omit `Lakona:Cluster`; the framework supplies local
defaults. The selected transport and serializer apply only to client-facing
endpoints. The framework-owned cluster channel is defined in
[Cluster RPC Composition](../cluster.md#cluster-rpc-composition), while the
separate control-message codec is defined in
[Session Lifecycle](../session.md#handshake-gate).

## Derived Runtime State

Generated server code should derive the full runtime model from the small configuration surface and project conventions.

From `Lakona:Node:Id`, it derives the local node identity.

From `Lakona:Sessions:Cleanup:IntervalSeconds`, it configures how often the
mandatory bounded session cleanup scans without requiring server code changes.

From `Lakona:Endpoints[]`, it derives:

- the RPC listener addresses
- the advertised client endpoints
- framework-owned endpoint transport wiring
- framework-owned endpoint serializer wiring
- endpoint-local RPC service exposure

From the generated project structure, it derives the local hotfix source:

- hotfix project: `Server/Hotfix/Server.Hotfix.csproj`
- hotfix assembly: `Server.Hotfix.dll`
- local build output under the hotfix project's target framework directory

From the default local topology, it derives:

- one-process in-memory Membership Table
- a virtual-partition Actor Directory; consecutive Membership views hand moved
  ranges to their new owner, while skipped views recover from surviving exact
  `ActorActivationCatalog` snapshots; incomplete recovery remains unavailable rather than
  being projected as absent
- gateway service
- project/game services as explicit additions outside the generated default
- loopback cluster transport defaults

When an endpoint opts in to Reliable Push, the framework supplies the following defaults.

- in-memory rolling history with count and byte limits
- cursor-based replay during the session resume window
- explicit state refresh when the missing suffix is unavailable

Users should not need to edit these derived values in normal local development.

## User-Facing Project Shape

Generated projects should guide users toward three editing areas:

```txt
Shared/Contracts/      RPC and callback DTOs
Server/App/            thin host composition, configuration, and actor state shells
Server/Hotfix/         services, actor behaviors, lifecycle reactions, actor startup, and timer callbacks
```

The framework still allows user-owned RPC contracts to live in any compiled shared assembly path and namespace. The generated project uses `Shared/Contracts/<Domain>/` as the recommended convention so new projects have one obvious place for RPC services, notification contracts, DTOs, and named RPC contract IDs.

The generated application includes a compact top-down multiplayer arena that demonstrates:

- name-based login creating or reconnecting an in-memory player session
- server-assigned player ids and deterministic client-side player colors
- client direction input with server-authoritative movement and simulation
- server-pushed world snapshots resolved from each player's current game session
- automatic projectiles, player-versus-player damage, monster spawning and pursuit
- health, score, death, five-second respawn, disconnect presence, and reconnect recovery
- generated hotfix-backed service binding calling current hotfix code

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
`InputSystemUIInputModule` for UI Toolkit, while gameplay movement is defined in
a generated Input Actions asset with WASD, arrow-key, and gamepad bindings.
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
Tuanjie and Godot accept only their current supported versions (`1.6.7` and
`4.6` respectively); Console has no client-engine version.

The generated arena must use the core Lakona.Game runtime model. RPC enters a
generated hotfix-backed service binding, and the current `Server/Hotfix`
implementation talks to the pre-created `GameWorldActor` state shell. The actor
owns all mutable world state and the 20 Hz simulation timer serializes gameplay
decisions through an activation-owned `[ActorTimer]` Behavior callback, without a
forwarding Actor call. The timer starts on login or resume and pauses when
the server detects the last disconnect. Session expiry releases the matching
offline player. Same-name login within the resume window retains player state.
Edit `Server/Hotfix/Game/GameRules.cs` and rebuild Hotfix to tune the rules.
Stopping the activation cancels the timer automatically.
Behavior remains reloadable through hotfix code. The generated project
must not use static mutable process state as the world concurrency model.

Sample and generated Actor `CallAsync` and `PostAsync` calls omit the optional
`cancellationToken` argument. Developers add it explicitly when their operation
needs cancellation; it is not a required part of ordinary Actor calls.

The hotfix startup owns the fixed local world actor explicitly:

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

The user should see Lakona.Game's core capabilities through a working game-server story instead of isolated infrastructure examples.

Generated clients use `Client.Generated.LakonaGameClient` as the single connection
entry point. Starter code creates one game client, calls `ConnectAsync`, then
accesses services through `gameClient.Api.Shared.*`. Starter code does not
construct `GameClientHello`, register callback bindings by hand, or expose the
lower-level generated `RpcClient`.

New Unity, Tuanjie and Godot arenas capture the selected endpoint at login.
After session establishment the client creates a fresh transport for each
recovery attempt. It pauses input during recovery and samples the current
direction on return. An individual failed input is never replayed and does
not sign the player out. A terminal connection or session state returns the
player to login. Existing user-owned scenes are unchanged.

## Health Endpoints

Generated projects should bind the management HTTP listener on loopback and
enable health and Hotfix admin routes independently. The listener, route
enablement, and loopback policy keys are defined in
[Configuration](../configuration.md#validation).

The generated server exposes:

- `GET /_lakona/health/live`: liveness, HTTP 200 with `{ "status": "ok" }`
- `GET /_lakona/health/ready`: readiness, HTTP 200 when guardrails pass or HTTP 503 with JSON diagnostics when they fail

Generated projects also enable Hotfix admin routes on this listener. Health
and admin routes remain loopback-only by default and do not open a second
HTTP port.

Generated local configuration should set `Lakona:Hotfix:DebugWatcher=On` so
`reload.signal` rebuilds reload the current output directory. The readiness
endpoint is where generated projects expose framework validation state. The
configuration file remains small and focused on source values.


## CLI Direction

The CLI should avoid options that disable Lakona.Game's core identity.

Do not introduce:

```bash
--no-hotfix
--hotfix false
--no-cluster
--cluster false
```

Select deployment support and Membership storage at generation time. Examples:

```bash
lakona-tool new --name MyGame --deploy-profile compose
lakona-tool new --name MyGame --membership-provider postgres
```

The Compose profile is a single-node local development deployment. Its image
publishes both App and Hotfix, and its business port uses UDP for KCP or TCP for
TCP/WebSocket. Compose binds the business listener to all container interfaces
and publishes it on host loopback; management HTTP stays private. Local dotnet
configuration remains loopback-only. See the generated `ops/CLUSTER_OPERATIONS.md`
for startup commands, host-port overrides and external Membership configuration.

Selecting an external Membership provider adds its storage integration; it does
not generate a split-node topology. Configure each deployed node's roles and
endpoints as described in [Cluster](../cluster.md).

Start interactive creation with the following command.

```bash
lakona-tool new --name MyGame
```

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

## Documentation Direction

Generated projects include a root `README.md` as the single authority and short
AI-agent entry files:

- `README.md`: project overview, generated options, build and run, project structure,
  where to edit, runtime model, client notes, configuration, tooling, and the
  bundled project-scoped Agent Skill location
- `AGENTS.md`: directs AI agents to read `README.md` first
- `CLAUDE.md`: directs Claude to read `README.md` first

The README leads with server startup, readiness, client startup and a live
rule change. It explains snapshot replacement and endpoint-specific replay.

Agent Skill distribution follows [Lakona Project Agent Skills](./agent-skills.md).
ProjectSystem writes the complete official Skill Pack under `.agents/skills/`
as part of the transactional project plan. Generated guidance asks developers
to commit that directory and does not require Node.js or a separate install
step.

## Repository Attributes

Every generated root `.gitattributes` starts with the .NET server profile:
cross-platform LF normalization for C#, MSBuild, JSON, XML, documentation,
PowerShell, shell, and deployment files; CRLF for Windows batch files; the
`csharp` diff driver for C#; and explicit binary treatment for signing and
certificate files.

The selected client engine adds its own profile:

- Unity and Tuanjie keep known text-serialized assets on LF, select
  `unityyamlmerge` for scenes and prefabs, and route common source art, media,
  fonts, models, and Unity packages through Git LFS. The generated README
  reminds developers that the repository-local merge-driver configuration must
  point to the selected editor's UnityYAMLMerge executable.
- Godot keeps `.godot`, `.tscn`, `.tres`, scripts, shaders, and configuration
  text-mergeable, while routing common source assets and Godot binary resource
  formats through Git LFS.
- Console projects retain the .NET server profile without imposing Git LFS.

Generated game-engine README files tell users to run `git lfs install` before
committing LFS-managed assets. The generated starter itself contains no
LFS-managed binary art, so project creation and its optional initial commit do
not depend on Git LFS being installed.

## Git Initialization

After transactionally writing generated files, `lakona-tool new` attempts safe
automatic `git init` and initial commit (`"Initial Lakona project"`). The
initializer skips when:

- Git is not available
- the project is inside an existing parent Git worktree
- the project root already has Git commits
- user.name or user.email is not configured (repo is initialized but no commit)

Project generation succeeds regardless of Git environment failures. The CLI
completion output and Hub identify Git follow-up work. After publication,
Git cancellation or a cleanup warning leaves the project in place.
Review Git inside that directory and retry only the unfinished step.

## Contract

A new user should be able to run the following from the directory where they
keep their projects:

```bash
lakona-tool new --name MyGame --client-engine godot --transport kcp --serializer memorypack
cd MyGame
lakona-tool run
```

In another terminal, check readiness with
`curl http://127.0.0.1:20080/_lakona/health/ready`. The CLI builds the server
solution and runs the App in the foreground. The interactive CLI and new Hub
forms use KCP and MemoryPack by default. The local server starts
without editing `appsettings.json`.

Generated projects should start with minimal required configuration, make
derived runtime state visible through health endpoints, and avoid asking new
users to understand optional infrastructure before the first working slice
runs.

The user should understand where to write:

- RPC contracts
- stable server orchestration
- hotfixable rules
- reliable business notifications

without needing to understand internal hotfix assembly paths, replay buffer implementation names, or cluster formation internals.
