---
name: agar-single-node-unity-mcp
description: Exercise Game.Unity.Agar against a single server through MCP for Unity in an already open editor. Use for interactive PlayMode verification of login, matchmaking, battle or settlement.
metadata:
  internal: true
---

# Agar single-node PlayMode

Follow [CONTRIBUTING](../../../CONTRIBUTING.md). Confirm through MCP that
the active editor is running `samples/Game.Unity.Agar/Client` from this
checkout. A TCP listener alone cannot identify the project. If unavailable,
report the missing prerequisite. Do not launch Unity or substitute batch
mode. The [sample setup](../../../samples/Game.Unity.Agar/README.md)
requires dependency restoration with Unity closed on first use or after
dependency changes.

## Prepare once

From the repository root, start the isolated Compose session and record its ID.

```powershell
pwsh -NoProfile -File scripts/game/local/test-agar-single-node-unity-mcp.ps1
```

Use `-UseLocalPersistence` for a local app build against known test databases
(`-Restore` if needed). For an existing server, skip preparation only after
verifying the checkout, build, single-node roles, endpoints and database
state. A gateway can return the same readiness response. Leave a borrowed
server running. Reuse an unchanged session across compatible tests.

## Choose the evidence

Refresh changed scripts through MCP, clear the console and run the requested
PlayMode test in `SampleClient.Gameplay.Tests`. Poll to completion.

| Goal | Test and limits |
| --- | --- |
| Guest login and lobby | `DotArenaThreeNodePlayModeTests.UnityClientDisplaysProfileAndLeaderboard` checks identity, profile and leaderboard UI. |
| Matchmaking and battle | `DotArenaThreeNodePlayModeTests.UnityClientCompletesThreeNodeMultiplayerSmoke` checks assignment, KCP attachment, match entry and world state. It does not assert queue timing or the AI-fill delay. |
| Settlement | `DotArenaTwentyClientLifecyclePlayModeTests.TwentyClientsCompleteMatchBattleSettlementAndLeaderboard` needs a fresh isolated database with an empty leaderboard. |

For narrower server evidence, use `MatchSettlementRulesTests` or
`SettlementPersistenceTests` in the sample's BusinessLogic.Tests project.
Persistence tests need dedicated PostgreSQL and Redis instances.

## Finish

Inspect failures in the PlayMode snapshot, Unity console and server logs.
Report the test, observed stages, server origin and cleanup. Stop only the
session created for this task, even on failure, using its printed command.

```powershell
pwsh -NoProfile -File scripts/game/local/test-agar-single-node-unity-mcp.ps1 -Stop -SessionId <id>
```
