# Testing

Tests must protect runtime contracts rather than mirror implementation details.

Bootstrapper integration tests build through the production `BuildAsync`
pipeline. They may supply the ServerApp assembly, a temporary Hotfix base
directory, and endpoint test doubles; do not maintain a second startup or
readiness composition in production code solely for tests. Hotfix composition
tests call the shared internal composition boundary or load a real fixture
through `HotfixManager`, rather than reflecting private manager methods.

## Validation Scope And Completion

Select validation from the behavior changed, credible failure risks, and existing
coverage. Reuse relevant tests first; add or update tests only where a changed
contract or reproduced defect lacks meaningful coverage. A change need not
modify test files when existing tests already cover the affected behavior.
For reversible, low-impact edits that do not change behavior, do not add tests
that merely restate the implementation.

| Change | Default validation | Reason to expand |
| --- | --- | --- |
| Text, links, or skill instructions | Relevant document, metadata, link, and diff checks | Changed distribution or rendered output needs the corresponding checks |
| Local behavior | Build the affected dependency graph and run relevant behavioral tests | Missing coverage, a failure, or unresolved integration risk |
| IDs, DTOs, serializers, or generated APIs | Relevant generator, compatibility, and affected consumer checks | Additional engine, transport, or language compatibility risk |
| Resource startup, connectivity, or readiness | Relevant failure-path tests and real dependency startup checks | Changed node roles or topology |
| Process wiring or recovery | The relevant process/container E2E | Explicit full-topology coverage or an applicable gate |

Treat the coverage table below as a map of contracts to assess, not a demand to
run every listed scenario whenever any file in that area changes. Preserve
required evidence for the affected contracts: compilation alone does not prove
runtime behavior, and in-process tests do not prove process or socket behavior.

A test command may supply the required build when it covers the same dependency
graph, targets, and generator configuration. Avoid a separate duplicate build.
Use `--no-restore` or `--no-build` only when the required inputs and outputs are
known current. Complete applicable commit, push, CI, and release gates at their
required stage; local focused validation does not replace those gates.

Once relevant checks and current-stage gates pass, stop verification. Broaden or
repeat it only after new changes, failures, or a concrete unresolved risk, and
identify that reason. Report what was checked and any blocked or unverified
outcomes; do not count a skipped check as a pass.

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

## Coverage By Contract

Ordering tests should use explicit phase signals and gates rather than racing
an assertion against a short peer timeout. A signal that a write has started
does not freeze connection state until the test resumes. Keep protocol deadline
checks separate from ordering checks; the test watchdog bounds a stuck test,
not the peer's expected response time. To create notification backlogs, bind a
controlled dispatch context, pause entry, observe receive/log events, and pump
callbacks while checking complete ordered payload identities. Synchronously
blocking a callback on the test runner's ambient context couples the test to
unrelated test scheduling. Ensure cleanup also runs when an assertion fails.

The repository test script builds `tests/Tests.slnx` and its fixtures once.
To avoid races between test projects, it waits for each project's test run to
finish before starting the next. The additional Release allocation check builds
its own Release dependencies. The two ProcessTests projects, the two
Game.Testing fixtures and the Hub installation fixture are build inputs.
The runner skips test discovery only for those five projects.

The script uses minimal console logging, retaining failure
details and final summaries, and writes TRX and hang sequences beneath
`artifacts/test/<configuration>/results/<project>`.

[Invoke-TestSuite.ps1](../../scripts/testing/Invoke-TestSuite.ps1) gives
each invocation a unique TRX path. The runner checks the exit code, run
completion, assembly, individual outcomes and required identities. A missing
report, a filter with zero matches or an entirely skipped project fails.
Ordinary project runs may skip environment-dependent tests. The repository
version checks, both Release cache-hit cases, selected daily suites and
the packaged Windows installation test must execute and pass. Update the
[selection and required cases](../../scripts/testing/TestEvidence.ps1)
together when renaming a required test.

Five minutes without test progress aborts the test host, so stalled tests can
be identified before the CI job timeout. Real dependency-packaging tests also
cancel their build and run operations after three minutes per case.

The default Debug run additionally executes the cluster client cache-hit tests
in Release. Client reuse is checked in both configurations; the zero-allocation
contract applies to optimized code, because Debug async state machines are heap
objects. Allocation measurements run on a dedicated thread, outside the test
runner's synchronization context.

| Area | Required coverage when changed |
| --- | --- |
| Actor messaging | Dispatch, responses, timeout, response validation, dead letters |
| Actor mailbox | Ordering, non-concurrency, backpressure, stop drain, metrics |
| Actor lifecycle | Startup, graceful stop, rollback, disposal |
| Actor tooling | Generated extensions, clients, source shape, diagnostics |
| RPC runtime | Encoding, dispatch, cleanup, admission, protocol limits |
| Transports | Cancellation, disconnect, backpressure, framing, security |
| Serializers | Roundtrips, compatibility, failure behavior |
| Starter/tooling | CLI, dependency planning, layout, template output |
| Game sessions | Resume, cleanup, callbacks, token validation, reliable push |
| Cluster | Lookup, expiry, dispatch, stale registration, node restart |
| Hotfix | Dispatch, reload, unload, watching, accessors, fallback |
| Unity samples | EditMode or PlayMode coverage for runtime behavior and shape |

## RPC sample listeners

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

## Extracted server package

Run `python scripts/game/ci/server_package.py --feed artifacts/nuget` after
packing the release candidates. Use a feed containing the Tool and runtime
packages selected by the [release workflow](nuget-publishing.md#what-gets-published).
The workflow first installs the exact Tool in a clean store, compares each
generated skill file to the repository and verifies server and client restores.
The separate extraction check compares the installed Tool and restored runtime
files to the selected archives, generates a Console project, packs its server
for the current machine and extracts the full package. Four CLI processes concurrently
install the same new version. Each successful return and a subsequent reinstall
must preserve the entire verified tree and leave the pointer unchanged. The
first boot must load the initial version. A live activation then selects the
new version, which must survive restart. Both starts must report readiness and
pass the generated client smoke scenario. The test overrides only loopback ports.
The work directory holds the run's logs. Supply `--dependency-source` for
each local non-Lakona feed when running offline.

## Full application host tests

Use the public `LakonaGameServer.BuildAsync` entry point (Game.Server 0.56.0+)
when a test needs production App discovery, full Hotfix DLL scanning/loading,
component startup, readiness and listeners. Do not reflect into the internal
bootstrapper or `BuildAsyncForTesting`.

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
entry points; do not resolve types from a separately loaded copy of the Hotfix DLL.

## Multi-node integration tests

Use `Lakona.Game.Testing` when one test needs several independent Lakona hosts
and the real Membership, Actor Directory, activation catalog, routing, or node
lifecycle. The package replaces only the infrastructure boundary which would
otherwise require processes and sockets: all nodes share one in-memory
Membership Table and use a programmable in-memory cluster network.

The test fixture, not `Lakona.Game.Testing`, owns application databases and
caches. Start PostgreSQL, MySQL, Redis, or another dependency once per fixture
and pass its connection details through `ConfigureNodes`. Role checks should
keep data-only resources out of gateway and battle nodes, just as production
configuration does.

Keep these layers distinct:

| Test layer | What it proves |
| --- | --- |
| Unit test | One component's rules and edge cases. |
| `Lakona.Game.Testing` | Several real Lakona hosts coordinate correctly in one process. |
| Provider contract | The real PostgreSQL or other provider obeys its storage contract. |
| Process/container E2E | Real sockets, process death, deployment wiring, and application traffic work together. |

An in-process `KillNodeAsync` cancels host shutdown and skips the graceful
Membership path. It models abrupt framework lifecycle interruption, but it is
not an operating-system process kill.

### Cross-process Actor shutdown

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
with its replacement; that is not permission to accept business work.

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

Logs, identities, exit codes, merged journals and `result.json` are retained
under `artifacts/shutdown-processes/<run>/`. A timed-out or forcibly killed node
is never counted as a passing shutdown. The database is stopped only after all
test processes exit; if cleanup is stuck, the script reports failure and leaves
the dependency available for diagnosis. These scenarios do not establish
arbitrary network partition safety or guarantee protection of external writes.

### Scheduled and sample validation

The scheduled and manually dispatchable `Daily Validation` workflow runs seeded
multi-node Membership restart scenarios, the Actor Catalog/Directory consistency
suites, and the complete Membership Table contract against required real
in-memory, PostgreSQL, Redis, and MySQL providers alongside the Godot generated-project E2E matrix. Its jobs
remain independent so a failure in one suite does not hide results from the
other. The provider job supplies `LAKONA_TEST_POSTGRES_CONNECTION`,
`LAKONA_TEST_REDIS_CONNECTION`, and `LAKONA_TEST_MYSQL_CONNECTION`; a skipped
provider contract is not a passing daily result.

Each provider has an explicit workflow step and runs the shared
`MembershipTableContractTests` behavior suite. A Repository Guard keeps all
four concrete test classes, categories, service dependencies, connection
variables, and workflow filters connected. External-provider tests skip when
their service is absent unless the workflow step sets
`LAKONA_REQUIRE_MEMBERSHIP_PROVIDER_TESTS=true`. Mandatory provider steps use
that switch so a missing connection variable fails instead of silently reducing
Daily Validation coverage. The InMemory step also provides its verified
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

The local Agar three-node E2E keeps a Unity client in an active match while
`data-1` is restarted. After the topology change, the client must recover both
connections, remain in the match, and receive at least ten newer world ticks.
The test then restarts `gateway-1` separately to verify graceful shutdown and
exact-incarnation replacement.

Unity tests use NUnit and Unity Test Framework. Use `[UnityTest]` with
`IEnumerator` for asynchronous Unity tests and alias assertions with
`using NUnitAssert = NUnit.Framework.Assert;`.

Run `pwsh -File scripts/unity/restore-samples.ps1 -Check` to verify the five
[sample manifests](../../samples/Common/README.md) and rebuild the ignored
caches with Unity closed. The SourceGen Sample Check workflow runs this check,
repository guards, the four RPC server builds and both game server test suites.
Agar uses dedicated PostgreSQL and Redis services.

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

Source-scan tests that read `src/**` must be updated when source files move or
are renamed.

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

Public skill packaging, metadata, and bundled-reference constraints remain in
`SkillPublicationRepositoryTests`. Neither guard compiles documentation examples,
checks remote URLs, detects all forms of duplicated code, or establishes that
prose matches runtime behavior; retain source-based semantic review and relevant
build/runtime verification for those claims.

## Repository Test Entry Point

When repository-wide validation is required by the selected scope or stage
gate, run the unified entry point from the repository root:

```powershell
pwsh -NoProfile -File scripts/test.ps1
```

The script already runs projects sequentially, isolates outputs by configuration,
records TRX results, detects hung tests, and includes the Release allocation
check in the default Debug run. Keep these behaviors in
[`scripts/test.ps1`](../../scripts/test.ps1), rather than copying its loop into
manual commands. For long runs, use the execution environment's persistent
process/session support and monitor completion without restarting the suite.
