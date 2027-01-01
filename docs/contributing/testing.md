# Testing

Choose a test that can observe the contract you changed. A mailbox test
can establish dispatch order. To verify that a second process can take
over an Actor after shutdown, exercise the handoff across processes.

## Validation Scope and Completion

Start with the changed behavior, the ways it could fail, and the coverage
you already have. Add or update a test when a changed contract or a
reproduced defect lacks meaningful coverage. Existing tests may be enough.
Avoid tests that simply mirror the implementation, especially for reversible
edits that leave behavior unchanged.

| Change | Default validation | Reason to expand |
| --- | --- | --- |
| Text, links, or skill instructions | Relevant [document, metadata, link, and diff checks](#documentation-consistency) | Changed distribution or rendered output needs the corresponding checks |
| Local behavior | Build the affected dependency graph and run relevant behavioral tests | Missing coverage, a failure, or unresolved integration risk |
| IDs, DTOs, serializers, or generated APIs | Relevant generator, compatibility, and affected consumer checks | Additional engine, transport, or language compatibility risk |
| Resource startup, connectivity, or readiness | Relevant failure-path tests and real dependency startup checks | Changed node roles or topology |
| Process wiring or recovery | The relevant process or container E2E | Explicit full-topology coverage or an applicable gate |

Use the [coverage table](#coverage-by-contract) to identify the contracts
at risk. A change in one area rarely requires every scenario in its row.
Compilation alone cannot prove runtime behavior. In-process tests cannot
establish that processes and sockets work together.

A test command can supply the build if it covers the same dependency
graph, targets, and generator configuration. Avoid duplicate builds.
Use `--no-restore` or `--no-build` only when you know the inputs and
outputs are current. Complete the applicable commit, push, CI, and release gates at
their respective stages.

Stop once the relevant checks and current-stage gates pass. Repeat or
expand verification only for a new change, a failure, or a concrete
unresolved risk. State the reason and report what passed, what failed,
and what remains blocked or unverified. Report skipped tests separately.

## Coverage by Contract

| Area | Required coverage when changed |
| --- | --- |
| Actor messaging | Dispatch, responses, timeout, response validation, dead letters |
| Actor mailbox | Ordering, non-concurrency, backpressure, stop drain, metrics |
| Actor lifecycle | Startup, graceful stop, rollback, disposal |
| Actor tooling | Generated extensions, clients, source shape, diagnostics |
| RPC runtime | Encoding, dispatch, cleanup, admission, protocol limits |
| Transports | Cancellation, disconnect, backpressure, framing, security |
| Serializers | Roundtrips, compatibility, failure behavior |
| Project tooling | CLI, dependency planning, layout, template output |
| Game sessions | Resume, cleanup, callbacks, token validation, reliable push |
| Cluster | Lookup, expiry, dispatch, stale registration, node restart |
| Hotfix | Dispatch, reload, unload, watching, accessors, fallback |
| Unity samples | EditMode or PlayMode coverage for runtime behavior and shape |

### Ordering and Backlogs

- Coordinate ordering assertions with explicit phase signals and gates.
  A notification that a write has started does not freeze the connection
  until the test resumes.
- Test protocol deadlines separately. A watchdog bounds a stuck test.
  A short peer timeout can race an ordering assertion.
- To create a notification backlog, bind a controlled dispatch context,
  pause entry, and observe receive or log events. Pump callbacks and check
  each complete payload identity in order. Synchronously blocking a callback
  on the runner's ambient context ties the result to unrelated scheduling.
- Run cleanup even when assertions fail.

## Workflow selection

Pushes to main and pull requests share a single
[anchored list of paths](https://docs.github.com/en/actions/concepts/workflows-and-actions/reusing-workflow-configurations#yaml-anchors-and-aliases)
in each affected workflow. The [trigger tests](../../tests/Lakona.RepositoryGuards.Tests/WorkflowTriggerTests.cs)
read both event lists, match a temporary Git tree and check the release decision
independently. Keep filters to the positive path glob syntax shared by Actions
and Git, or update the test matcher when introducing new syntax.

| Change | Checks | Automatic publication |
| --- | --- | --- |
| Git hooks, version guards, package or release scripts under scripts/nuget | Repository | None |
| Shared build inputs under build, root Directory.Build files or global.json | Repository and source-generated samples | Only recognized release inputs |
| Shared test runners | Repository and source-generated samples | None |
| Documentation rules or checker | Repository and Docs | None |
| Maintained documentation | Docs | None |

The release guard selects packages and Hub separately from the event filters.
A matching path can require verification without changing a release identity.

## Repository Test Entry Point

When the scope or stage gate requires repository-wide validation, run
the [test script](../../scripts/test.ps1) from the repository root.

```powershell
pwsh -NoProfile -File scripts/test.ps1
```

The script builds `tests/Tests.slnx` and its fixtures once for the selected
configuration. It runs one project at a time to prevent races, isolates
outputs by configuration, and keeps failure details and final summaries
in the console. Find TRX results and hang sequences under
`artifacts/test/<configuration>/results/<target file stem>`. Five minutes without
progress aborts the test host. Real dependency-packaging tests also cancel
their build and run operations after three minutes per case.

The two ProcessTests projects, the two
Game.Testing fixtures and the Hub installation fixture are build inputs.
The runner skips test discovery only for those five projects.

[Invoke-TestSuite.ps1](../../scripts/testing/Invoke-TestSuite.ps1) gives
each invocation a unique TRX path. It queries MSBuild for `TargetFileName`
with the selected configuration and artifacts path. This keeps the Agar and
MMO reports separate even though both projects are named `BusinessLogic.Tests`.
An explicit `-ResultsDirectory` changes only the report location. The runner
counts each verified execution even when display names repeat.
It checks the exit code, run
completion, assembly, individual outcomes and required identities. A missing
report, a filter with zero matches or an entirely skipped project fails.
Ordinary project runs may skip environment-dependent tests. The repository
version checks, both Release cache-hit cases, selected daily suites and
the packaged Windows installation test must execute and pass. Update the
[selection and required cases](../../scripts/testing/TestEvidence.ps1)
together when renaming a required test.

The default Debug run also builds the Release dependencies for the cluster
client cache-hit tests and runs those tests in Release. Both configurations
check client reuse. The zero-allocation assertion requires optimized code
because Debug async state machines are heap objects. Measurements run on
a dedicated thread outside the test runner's synchronization context.

Keep this orchestration in `scripts/test.ps1`. For long runs, use a persistent
process or session and monitor it through completion without restarting it.
When a source file moves or changes name, update any source-scan tests
that read it under `src/**`.

## Full Application Host Tests

Use the public `LakonaGameServer.BuildAsync` entry point (Game.Server 0.56.0+)
when a test needs production App discovery, full Hotfix DLL scanning/loading,
component startup, readiness and listeners. Do not reflect into the internal
bootstrapper or `BuildAsyncForTesting`.

Bootstrapper integration tests may supply a ServerApp assembly, a temporary
Hotfix base directory, and endpoint doubles. Keep one production startup
and readiness pipeline. Hotfix composition tests should call the shared
internal composition boundary or load a real fixture through `HotfixManager`.
Avoid reflection into private manager methods.

For Game.Server 0.56.1+, assert initial Hotfix contract failures at `BuildAsync`.
A component registration probe should observe zero calls on failure. Use
`StartAsync` to test per-generation Startup, service activation and rollback.

```csharp
var host = await LakonaGameServer.BuildAsync(
    Array.Empty<string>(),
    builder =>
    {
        builder.ConfigureAppConfiguration(configuration =>
            configuration.AddInMemoryCollection(testConfiguration));
        builder.AddServices(services => services.AddSingleton(testDatabase));
    },
    applicationAssembly: typeof(AppMarker).Assembly,
    baseDirectory: testDeploymentDirectory);
try
{
    await host.StartAsync(cancellationToken);
    var placement = new ActorPlacement<CharacterActor, long>(
        host.Services.GetRequiredService<IActorPlacementService>(), characterId);
    await placement.EnsureAsync(initialData, cancellationToken);
    // Exercise the application's real Actor calls through its RPC/lifecycle entry.
}
finally
{
    try { await host.StopAsync(CancellationToken.None); }
    finally
    {
        if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
        else host.Dispose();
    }
}
```

`testConfiguration` supplies isolated node identity, roles, Membership and listener
ports. `testDeploymentDirectory` contains the normal Hotfix artifact layout
(for example `hotfix/Server.Hotfix.dll` with the development watcher configured).
Choose a type in the stable ServerApp assembly for `AppMarker`. The selected
assembly must own the application marker referenced by the Hotfix DLL.
The directory sets the artifact base and leaves the working directory unchanged.
The caller starts the host and manages its lifetime. This API
does not automatically provision databases or choose free ports.

The overload without an explicit assembly uses the entry assembly.
Both overloads share the same build pipeline as `RunAsync`. For a complete runnable
fixture covering nested initialization, existing activation reuse, failed-start
rollback and retry, see
[BootstrapperLifecycleTests](../../tests/Lakona.Game.Server.Tests/Hosting/BootstrapperLifecycleTests.cs).
It calls the public builder, loads a real Hotfix artifact, and enters the actual
Actor mailbox. Use stable lifecycle contracts or external RPC for Hotfix business
entry points. Do not resolve types from a separate copy of the Hotfix DLL.
Those types have a different identity from the ones the host loaded.

## Multi-Node Integration Tests

| Test layer | What it proves |
| --- | --- |
| Unit test | One component's rules and edge cases. |
| `Lakona.Game.Testing` | Several real Lakona hosts coordinate correctly in one process. |
| Provider contract | The real PostgreSQL or other provider obeys its storage contract. |
| Process/container E2E | Real sockets, process death, deployment wiring, and application traffic work together. |

Use `Lakona.Game.Testing` for several independent hosts in one process.
The hosts run real Membership, Actor Directory, activation catalog, routing,
and node lifecycle code. They share an in-memory Membership Table and a
programmable in-memory cluster network. `KillNodeAsync` cancels host
shutdown and skips the graceful Membership path. This models abrupt
interruption of the framework lifecycle within the test process. Use a
process test for operating-system termination.

The fixture owns application databases and caches. Start PostgreSQL,
MySQL, Redis, or another dependency once per fixture and pass its
connection details through `ConfigureNodes`. Apply production role checks
so gateway and battle nodes never receive data-only resources.

### Cross-Process Actor Shutdown

Run `pwsh -NoProfile -File scripts/game/ci/test-actor-shutdown-processes.ps1`
for the focused Actor shutdown regression. It requires .NET 10, Docker and
Python 3.10 or newer. The script builds the non-packable ProcessTests App/Hotfix
fixtures from local source, starts an isolated PostgreSQL Membership container,
and runs one gateway and two worker OS processes over the production TCP stack.
It sends Ctrl+C on Windows or SIGINT on Unix, restarts a worker with the same
NodeId, and finally stops the last Active node. It does not require Unity or
change an application's deployment.

The fixture holds one admitted Actor call to verify drain-before-Stopping, then
holds ActorStop until a replacement has processed concurrent requests. A
transparent directory decorator records the real catalog's exact release and
its conditional result. Assertions cover concurrent placement, surviving
owner/incarnation/activation claims before and after old-process exit, replay
from the old incarnation after a same-NodeId restart, and last-node cleanup.
The replay also pairs the old incarnation with the new activation ID to
verify that an activation ID cannot authorize cleanup on its own.
Per-process execution journals are merged using the same machine's monotonic
clock to reject overlapping or duplicate execution, missing replies, extra
activations, or missing/duplicate ActorStop. A retiring Actor object may coexist
with its replacement. Only the replacement may accept new business work.

A second run holds a real method beyond the framework drain deadline with a
longer host stop budget. It requires an explicit timeout decision, a rejected
new request, one uninterrupted owner, no graceful Membership writes and a
nonzero exit caused by the drain failure. Only after the old process exits may
a new incarnation recover the Actor.

The daily and manual `Daily Validation` process job runs these cases once
alongside three failure scenarios. Select a single case with `-Scenario`.

| Scenario | Required outcome |
| --- | --- |
| `graceful` | Ordered drain, handoff and final cleanup described above. |
| `timeout` | Preserve the failed drain through host shutdown and restart. |
| `crash` | Kill only the held test worker. Record one execution entry with no exit and an unavailable response. A surviving worker takes over before the crashed name rejoins. |
| `replacement` | Start a new process with the same name while the original call is in flight. Only the new identity owns the current claim. The admitted old call may finish. Its cleanup cannot erase that claim. |
| `outage` | Temporarily deny connections to the run's own PostgreSQL database. Confirm warm routing during a short outage. During a sustained outage all three processes must close admission and exit before cold recovery. |

Each convergence check compares every local view with an independent table
read by cluster, version, node, incarnation and ProbeActor host descriptor.
Workers become Active before publishing their capabilities. The driver waits
for every expected worker to advertise and checks the actual candidates
and selected host during replacement. It checks each request ID against
its intended process, incarnation and activation, including calls that never
entered, entered without a recorded exit or finished without a confirmed reply.

Logs, identities, exit codes, merged journals and `result.json` stay under
`artifacts/shutdown-processes/<run>/`. An unexpected timeout or forced kill
fails the run. The script stops the database after all test processes exit.
If cleanup stalls, it reports failure and leaves the database available for
diagnosis. These scenarios do not establish arbitrary network-partition or
database-outage safety.

## RPC Sample Listeners

After `scripts/rpc/check-generated-code.ps1` builds the four sample servers,
run `pwsh -NoProfile -File scripts/rpc/test-sample-listeners.ps1` with the
same `-Configuration`. The test uses the actual sample launcher with
`-SkipBuild`. It runs the three Unity sample servers on loopback without
starting the Unity editor, checks duplicate binds and verifies the original
servers survive. It only stops processes started by this test.

## Local package verification

Run `pwsh -NoProfile -File scripts/run-e2e.ps1 -Feed LocalFeed -FindAvailablePort`
to build the current packages, install their Tool in a new directory, and
exercise login and push. The [candidate builder](../../scripts/nuget/ReleaseCandidates.ps1)
discovers projects below `src` and builds the Release graph once. It checks
the archive identities, dependencies, and payloads against the project versions
and evaluated pack inputs. Each run retains `candidates.json` beside the report.

The [restore checks](../../scripts/nuget/CandidateRestore.ps1) compare the
installed Tool, generated skill files and restored Lakona packages to this
batch. Use `-DependencySource` to select offline sources for other dependencies.
Compose checks the published runtime dependencies and assemblies in the final
image. The daily Godot job verifies the engine client and the server before
starting the cluster. `ProjectReference` and `NuGetOrg` still run the source Tool.

Both the scaffold matrix and the daily Godot script limit each external
command to 600 seconds by default. Set `-CommandTimeoutSeconds` for slower
builds. Readiness checks and the CI job keep their own limits. Each command
streams stdout and stderr to separate files in the run's `logs` directory.
On timeout the runner stops the process tree, checks exit and drains both
streams. Cleanup failures fail the run even after a successful client check.
For the matrix, inspect the error field in `summary.json` alongside the
phase results. A failure preserves the scaffold and the original error.

## Extracted Server Package

After [packing the release candidates](nuget-publishing.md#verify-local-packages),
use the Tool and runtime packages selected by the [release workflow](nuget-publishing.md#what-gets-published).
The workflow first installs the exact Tool in a clean store, compares each
generated skill file to the repository and verifies server and client restores.

```powershell
python scripts/game/ci/server_package.py --feed artifacts/nuget
```

Supply `--dependency-source` for each local non-Lakona feed when offline.
The [package test](../../scripts/game/ci/server_package.py) keeps logs in its
work directory and overrides only loopback ports at startup.

1. **Pack and extract.** The script installs the packaged CLI in isolation,
   scaffolds a Console project, selects a non-default build tag in
   `Server/BuildTag.props`, and packs the server for the current machine.
   It compares the installed Tool and restored packages with the selected
   archives. Packaging must
   preserve the project's `appsettings.json` and selected build tag.
2. **Install without activating.** Four CLI processes install the same new
   Hotfix version concurrently. Each successful return and a subsequent
   reinstall must leave a complete, verified version tree. The pointer
   must still select the initial version.
3. **Activate and restart.** The first boot must load the initial version.
   Live activation must move both `currentPointerVersion` and `loadedVersion`
   to the new version. Restart must load that version again.

Both boots must become ready, report the development watcher off, load
generated business methods, and pass the generated client smoke scenario.
The selected `buildTag` must agree across `lakona-server.json`, both
`hotfix.json` manifests, and the running host's `/hotfix/status` response
on each boot.

## Scheduled and Sample Validation

### Daily Validation

The scheduled and manually dispatchable [Daily Validation workflow](../../.github/workflows/daily-validation.yml)
runs seeded multi-node Membership restart scenarios, Actor Catalog and
Directory consistency tests, and the shared `MembershipTableContractTests`
suite. The generated Godot project E2E matrix runs independently so a
failure in one job leaves the other job's results visible.

In-memory, PostgreSQL, Redis, and MySQL each have a mandatory provider step.
The external steps supply `LAKONA_TEST_POSTGRES_CONNECTION`,
`LAKONA_TEST_REDIS_CONNECTION`, and `LAKONA_TEST_MYSQL_CONNECTION`
respectively. Local tests may skip an absent service. Mandatory steps set
`LAKONA_REQUIRE_MEMBERSHIP_PROVIDER_TESTS=true` so missing connections fail
the job. A skipped contract cannot satisfy daily validation. A Repository
Guard checks the four concrete classes, categories, services, connection
variables, and workflow filters together.

The InMemory step also provides its verified
TRX to the three external steps in that job. Each step must pass every
shared case with the same theory arguments plus its selected provider tests.
A successful local helper test cannot substitute for the storage contract.

The separate `MembershipPermissions` suite verifies **both** relational
providers with restricted runtime accounts. Its setup creates and removes a
random account and an isolated schema or database per case. Only enable
`LAKONA_TEST_MEMBERSHIP_PERMISSIONS=true` on disposable PostgreSQL and MySQL
instances whose test administrators may create accounts and grant table
access. The daily job uses its service containers and the existing provider
connection variables. Ordinary provider checks do not manage accounts.
The MySQL preflight lock test takes a write lock on its own temporary
Membership table. It needs `LOCK TABLES` on the test database.

### Unity Samples

Unity tests use NUnit and Unity Test Framework. Use `[UnityTest]` with
`IEnumerator` for asynchronous Unity tests and alias assertions with
`using NUnitAssert = NUnit.Framework.Assert;`.

Run `pwsh -File scripts/unity/restore-samples.ps1 -Check` to verify the five
[sample manifests](../../samples/Common/README.md) and rebuild the ignored
caches with Unity closed. The [SourceGen Sample Check workflow](../../.github/workflows/sourcegen-sample-check.yml)
runs this check, repository guards, both game server test suites, the four RPC
server builds, and the [sample listener checks](#rpc-sample-listeners). Agar
uses dedicated PostgreSQL and Redis services.

Run `pwsh -File scripts/unity/test-samples.ps1` with an activated Unity 2022.3
editor to test clean copies without a previous Library or NuGet cache. Set
`UNITY_PATH` or pass `-UnityPath` when the editor is installed elsewhere.
EditMode covers all five clients. PlayMode checks the Agar offline game,
MMO presentation and RPC shutdown. Logs and NUnit results stay under
`.tmp/ut/`. On main, set the repository variable `LAKONA_UNITY_CI=true` to
enable this job on a licensed self-hosted runner labeled `unity-2022`.

Run `pwsh -File scripts/rpc/test-unity-sample-shutdown.ps1` to verify the Unity
RPC testers when a component closes during connection, login, or polling.
It restores the sample dependencies in isolated projects and runs the PlayMode
tests for WebSocket, TCP and KCP, including a TCP peer that holds its socket
open without replying.

The local Agar three-node E2E keeps a Unity client in an active match while
`data-1` is restarted. After the topology change, the client must recover both
connections, remain in the match, and receive at least ten newer world ticks.
The test then restarts `gateway-1` separately to verify graceful shutdown and
exact-incarnation replacement.

## Documentation Consistency

Run `pwsh -NoProfile -File scripts/rpc/check-docs-consistency.ps1` for maintained
Markdown changes. It inventories tracked and non-ignored untracked Markdown,
including sample READMEs and public/private skills, excluding embedded packages
and generated caches.

The guard checks explicit relative Markdown links and reference definitions,
local heading/HTML anchors, literal repository script paths and `-Sample`
values in fenced examples, identical code blocks of at least eight non-empty
lines within one document, and changelog milestone/release format. It also
checks selected retired APIs and required authority links. Its regression
fixtures run through the repository guard suite.

`SkillPublicationRepositoryTests` covers public skill packaging, metadata,
and constraints on bundled references. Both guards leave example compilation,
remote URLs, and semantic accuracy to separate checks. They can also miss
some duplicate code. Verify behavioral claims against the source and use
the relevant build or runtime checks.
