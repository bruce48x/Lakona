---
name: agar-three-node-e2e
description: Validate Game.Unity.Agar multiplayer traffic and node recovery with the dedicated local three-node Compose and Unity PlayMode test. Use when real topology or recovery evidence is needed.
metadata:
  internal: true
---

# Agar three-node recovery

Follow [CONTRIBUTING](../../../CONTRIBUTING.md). Use this test only on a
dedicated environment. It restarts game nodes and kills the entire game
cluster during recovery checks.

## Run

Use Docker Compose and the project's Unity editor. The runner copies the
client and its restored dependencies to a temporary project so Unity can
update packages and settings without changing the checkout.
Follow the [sample setup](../../../samples/Game.Unity.Agar/README.md) to
restore dependencies on first use or after dependency changes. Run from the
repository root.

```powershell
pwsh -NoProfile -File scripts/game/ci/test-agar-three-node.ps1
```

Use `-UnityPath` or `UNITY_PATH` for a nonstandard editor location.
`-TimeoutSeconds` controls the shared time budget for startup and waits.
The [runner](../../../scripts/game/ci/test-agar-three-node.ps1) uses fixed
container names and ports. Run serially even across worktrees.

Start fresh for current-code verification. If resources already exist, check
their owner before proceeding. `-ProjectName` selects the Compose project.
`-ReuseEnvironment` requires a dedicated retained test topology and still
disrupts it. Use `-SkipBuild` only with known current images. Both
`-KeepEnvironment` and `-ReuseEnvironment` leave resources in place.
Preserve borrowed environments.

## Interpret the run

The default test waits for Unity traffic before restarting `data-1`.
A custom `-TestFilter` selects one fully qualified PlayMode test and skips
that synchronized restart. For settlement use
`SampleClient.Gameplay.Tests.DotArenaTwentyClientLifecyclePlayModeTests.TwentyClientsCompleteMatchBattleSettlementAndLeaderboard`
on a fresh database with an empty leaderboard.

Both paths test gateway replacement, whole-cluster crash recovery and a
second default smoke. Inspect the printed run directory under
`.tmp/agar-three-node` before retrying.

- `initial/` and `recovery/` each hold their own NUnit XML and Unity log.
  Only the twenty-client test produces `lifecycle-report.json` with gameplay
  and settlement evidence.
- `topology.jsonl` records observed node incarnations before and after
  restarts. Check missing or repeated identities against Compose logs,
  service status and Redis Membership test output.

Report the actual filter, traffic and restart coverage, both PlayMode
outcomes, artifacts and cleanup. A cleanup failure leaves work unresolved.
