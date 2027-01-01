# Game.Unity.MMO

`Game.Unity.MMO` is a minimal MMORPG-style sample for **server-authoritative state synchronization**. It complements `Game.Unity.Agar`: Agar demonstrates client frame-sync simulation, while this project keeps movement, combat, death, respawn, monsters, and AOI on the server.

## Network shape

The client owns exactly **one WebSocket connection** to the `world` RPC service on `127.0.0.1:20100/ws`.

- client → server: enter/leave and sequenced movement or attack Commands;
- server → client: authoritative AOI-filtered World Snapshots at 10 Hz;
- client-only work: input collection, interpolation, camera, and presentation;
- server-only work: position integration, command validation, targeting, damage, death, respawn, monster AI, and interest management.

There is no KCP side channel, matchmaking connection, client battle settlement, or client-authored state.

Each admitted character holds one slot until it leaves or its session expires.
Death, waiting for respawn and reconnecting keep that slot. A new session for
the same normalized name takes control with a fresh command sequence, no movement
and no pending attack. It inherits the character's position, health, attack
cooldown and respawn countdown. The same session retains its sequence across
recovery. Names identify characters for this demo only. Authenticate the owner
before permitting a takeover in a production game.

The sample hosts the WebSocket endpoint and zone on **one node**. The zone
checks capacity and prepares the first snapshot before starting a session on
that connection. A full zone returns code 2 without issuing a resume ticket.
Retry on the same connection once a slot opens. A repeat entry on a bound
connection can only refresh its own character. On takeover the zone ignores
the old session immediately and the service requests its termination after
the actor turn. Rebuild the host and Hotfix together for the internal zone
messages. The public world RPC methods and payloads are unchanged.

The Unity wrapper represents one login attempt. Input requires admission and
a live, active session. Unity pauses input during recovery, resumes with the
current controls and allows one command at a time. After rejection or terminal
session loss, use **Enter World** to start a fresh attempt.

If the enter-world handler throws, the client receives an `EnterWorldReply` with `Code` set to `WorldResultCodes.ServerInternalError` (`1000`). The exception handler is registered in [HotfixStartup.cs](Server/Hotfix/HotfixStartup.cs).

## Run

With Unity closed, [restore the client dependencies](../Common/README.md) from the repository root.

```powershell
pwsh -NoProfile -File scripts/unity/restore-samples.ps1 -Sample Game.Unity.MMO
```

1. Build Hotfix once so the stable host can load it:

   ```powershell
   dotnet build samples/Game.Unity.MMO/Server/Hotfix/Server.Hotfix.csproj
   ```

2. Start the server:

   ```powershell
   dotnet run --project samples/Game.Unity.MMO/Server/App/Server.App.csproj
   ```

3. Open `samples/Game.Unity.MMO/Client` with Unity 2022.3 LTS. Open `Assets/Scenes/World.unity`.
4. Enter Play Mode, type a character name, and select **Enter World**.

Use WASD or arrow keys to send movement intent. The perspective camera follows the local character across the large 240 × 240 world. Characters automatically swing a visible cuboid sword at the nearest monster in authoritative attack range; the client only chooses a target, while the server owns cooldown, range, damage, death, and respawn. Open a second Unity Editor or standalone build with another name to observe the same authoritative Zone.

## OpenTelemetry

`Server.App` includes the OpenTelemetry SDK and exports Lakona traces, metrics,
logs, .NET Runtime metrics, and Application HTTP request traces through OTLP.
Point it at any OpenTelemetry Collector with standard environment variables:

```powershell
$env:OTEL_SERVICE_NAME = "lakona-game-unity-mmo"
$env:OTEL_EXPORTER_OTLP_ENDPOINT = "http://127.0.0.1:4317"
$env:OTEL_EXPORTER_OTLP_PROTOCOL = "grpc"
dotnet run --project samples/Game.Unity.MMO/Server/App/Server.App.csproj
```

The fallback service name is `lakona-game-unity-mmo`, and
`service.instance.id` comes from `Lakona:Node:Id`. The Unity client does not
include the OpenTelemetry SDK; this setup intentionally covers server-side
telemetry only.

## Architecture

`Server/App` contains stable host configuration and the `ZoneActor` state shell. `Server/Hotfix` owns all mutable game rules and the fixed-rate timer. `Shared` contains only RPC DTOs and constants required to interpret snapshots; it contains no battle simulation.

The first vertical slice deliberately uses one `greenfield` Zone and in-memory Character state. Production extensions should add account/Character persistence and explicit cross-Zone transfer without moving live Zone state into RPC services.

See [CONTEXT.md](CONTEXT.md) for the sample's domain language.

## Validate

```powershell
dotnet build samples/Game.Unity.MMO/Server/Hotfix/Server.Hotfix.csproj
dotnet test samples/Game.Unity.MMO/tests/BusinessLogic.Tests/BusinessLogic.Tests.csproj
```

In Unity Test Runner, run the EditMode suite to verify that `World.unity` remains playable, is included in the build, and contains the MMO client, camera, and authored world preview.
