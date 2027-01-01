# Lakona.Game.Client

Engine-neutral Game client connection, session, heartbeat, and reliable-push
primitives. Use the project's generated `LakonaGameClient` as the application
entry point; the package does not depend on Unity, Godot, or a transport.

## Install

```powershell
dotnet add package Lakona.Game.Client
```

Reference the chosen transport, serializer, and shared business contracts.
Generated projects supply their matching client and compiler configuration.

Client projects automatically receive the generated `LakonaGameClient` from
their Game client reference. Package references and project roles determine
generation; no client generation switches or assembly markers are required.

Automatic recovery needs a transport factory and a server-issued session
ticket. The single-transport constructor supports one connection. Disconnecting
without a recoverable session or replacement transport ends the connection
without entering a retry loop.

## Single-threaded players

Use the WebSocket package's Unity assets and pass a transport factory to
`LakonaGameClientOptions` for recovery. The player loop drives the initial
connection, Game hello, periodic and recovery heartbeats, cursor retries and
reconnection. `ConnectTimeout` covers transport startup and Game hello together
on every attempt. It defaults to eight seconds on this path and to infinite
on native transports. The server still supplies the heartbeat and resume
window settings. Custom recovery schedulers and cursor stores must also work
on the host's event loop.

## Guides

- [Game client lifecycle](https://github.com/bruce48x/Lakona/blob/main/docs/session.md#game-client-lifecycle): connection states, automatic recovery, transport factories, and disposal.
- [Sessions and reliable push](https://github.com/bruce48x/Lakona/blob/main/docs/session.md): handshake, establishment, notifications, and recovery boundaries.
- [Source generation](https://github.com/bruce48x/Lakona/blob/main/docs/rpc/source-generation.md): generated facade configuration and contract bindings.
- [Logging](https://github.com/bruce48x/Lakona/blob/main/docs/logging.md): provider setup and application-owned lifetime.
- [Integrate Game client](https://github.com/bruce48x/Lakona/blob/main/skills/lakona-integrate-game-client/SKILL.md): agent workflow for connection UI, business login, recovery, and engine dispatch.

Use the compatible `.agents/skills/` copy in generated projects. The integration
skill includes a Unity presenter example; application callbacks and UI remain
owned by the engine's main-thread dispatch mechanism.
