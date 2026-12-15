---
name: game-godot-chat-e2e
description: Verify the Game.Godot.Chat sample's server and C# clients over WebSocket and MemoryPack, including session recovery, reliable replay and optional Hotfix watcher checks.
metadata:
  internal: true
---

# Godot Chat RPC and recovery

Follow [CONTRIBUTING](../../../CONTRIBUTING.md). Use the
[sample runner](../../../samples/Game.Godot.Chat/test-game-godot-chat-e2e.ps1)
when the question concerns this sample's network behavior. It runs a real
server and a .NET harness using the sample's LoginClient and ChatClient.
It leaves Godot scene loading, input and rendering untested.

Run from the repository root.

```powershell
pwsh -NoProfile -File samples/Game.Godot.Chat/test-game-godot-chat-e2e.ps1
```

Choose a free `-Port` if occupied. Leave unrelated processes running.
`-TimeoutSeconds` bounds readiness and individual push and session phase waits.

## What counts as success

The baseline checks login, binding and chat push. It disconnects one client
while a peer sends two messages, then verifies that the original session
resumes, both messages replay in order without duplicates, and the existing
proxy still sends and receives messages.

Add `-VerifyHotfixWatcher` for live reload. The runner edits an isolated copy
of ChatService, rebuilds Hotfix and checks for a changed `reload.signal`.
Require the new log token from a subsequent RPC on the same server process.
A successful build alone cannot establish reload.

Inspect `client.out.log`, `server.out.log` and `server.err.log` in the printed
run directory. Failed runs retain the workspace. Use `-KeepArtifacts` for
successful runs when inspecting the harness or build outputs.

Report the command, observed stages, first failure and log location. Keep
verification read-only in the checkout. For an authorized repair, fix the
cause and rerun the affected flow.
