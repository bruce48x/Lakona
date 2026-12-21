# Lakona.Rpc.Transport.WebSocket

WebSocket client and server transport for Lakona.Rpc. Use `WsTransport` on the
client and `WsConnectionAcceptor` with the server host.

## Install

```bash
dotnet add package Lakona.Rpc.Transport.WebSocket
```

## Unity WebGL and Tuanjie

Install this package with NuGetForUnity. Keep the package's `unity/` folder
alongside the managed assemblies. It contains the UnityWebSocket bridge and
its license. No separate UnityWebSocket installation is required.

Create the transport in `Awake` or later, after player initialization.

```csharp
using Lakona.Rpc.Transport.WebSocket;

var transport = new WsTransport("wss://game.example.com/ws");
```

Unity WebGL and compatible mini-game players use the host's JavaScript
`WebSocket`. Configure the host's allowed socket domains and TLS endpoint.
The Unity Editor, native players, Godot and .NET use `ClientWebSocket`.
The bridge installs a player-loop scheduler for RPC and Game clients using
this transport. Their connection timeout defaults to eight seconds on these
players. Set `ConnectTimeout` on the client options to change it. Game clients
need a fresh transport for each recovery attempt.

```csharp
var options = new Lakona.Game.Client.LakonaGameClientOptions(
    () => new WsTransport("wss://game.example.com/ws"), serializer)
{
    ConnectTimeout = TimeSpan.FromSeconds(8)
};
```

Use a logger compatible with the host. Avoid thread-backed console providers,
blocking waits and caller-owned system timers on single-threaded players.
A suspended host processes elapsed deadlines when the player loop resumes.

## Guides

- [Transport contract](https://github.com/bruce48x/Lakona/blob/main/docs/rpc/transport-contract.md): initialization, memory ownership, cancellation, and shutdown.
- [RPC hosting](https://github.com/bruce48x/Lakona/blob/main/docs/rpc/architecture.md): server composition and lifecycle.
- [Game client integration](https://github.com/bruce48x/Lakona/blob/main/skills/lakona-integrate-game-client/SKILL.md): recovery-capable transport factories.
