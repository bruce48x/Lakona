# Hotfix Architecture

Lakona hotfix lets game behavior reload without replacing the stable server
host. Stable `Server.App` owns actor state types, RPC contracts, host wiring,
and runtime integration. Reloadable `Server.Hotfix` owns services, actor
behavior methods, actor lifecycle hooks, timer callbacks, complete Application
HTTP declarations and handlers, and business rules.

Package identity, `LakonaBuildTag`, artifact names, installation, activation,
rollback, and multi-node rollout are defined by
[Packaging and Deployment](../deployment.md).

`LakonaBuildTag` is the cluster-wide compatibility boundary. The Hotfix
`Version` is only a package generation: nodes may temporarily advertise
different Hotfix versions during a rolling reload, but every node must have the
same BuildTag before it can join the cluster.

## Boundaries

| Layer | Owns |
| --- | --- |
| `Shared` | RPC contracts, callback contracts, DTOs, named RPC contract ids |
| `Server.App` | actor state shells, host configuration, stable runtime services, actor/timer DTOs, generated RPC binders |
| `Server.Hotfix` | RPC implementations, complete HTTP services, `[HotfixComponent]` helpers, `[HotfixBehaviorOf]` actor methods, `[ActorStart]`, `[ActorStop]`, timer callbacks |

Generated `Server.App` grants internal access only to its paired
`Server.Hotfix` assembly. This is the deliberate application-level exception
to the normal no-friend rule: reloadable behavior must operate on internal
stable Actor state without publishing mutable state as application API. The
grant must not include framework packages, tests, or additional application
assemblies. Lakona does not define a framework-level friend attribute; the
paired assembly grant and the Hotfix analyzer are the complete access model.

Hotfix code is loaded through `HotfixManager`. Reload validation builds a
dispatch table, verifies required contracts, creates a candidate service
provider, and activates publication participants inside a candidate generation
scope. The candidate becomes current only after every activation succeeds; a
failed activation rolls back candidate-created actors without exposing the
candidate to ordinary requests.

Publication extensions register `IHotfixRuntimePublicationParticipant` with the
stable host. Its validation and preparation phases precede candidate component
startup; the returned `IHotfixRuntimePublicationTransaction` then activates,
commits after publication, or rolls back on failure. Transactions are disposed
after completion. Startup Actors participate through this same transaction
contract, with their own rollback bookkeeping.

The manager checks the rollback deadline and resolves the candidate dispatch
scope's timer backend before the first participant reserves resources.
Preparation keeps its existing caller context. Activation and rollback enter
the candidate with the same resolved dependencies. If the candidate is already
closed, rollback cannot run against the serving generation. Transaction
disposal and candidate retirement still proceed independently. Cancellation
uses the same cleanup order and preserves failures alongside the cancellation.

### Upgrading to Game.Server 0.54.0

The unused `IHotfixCandidateRollbackParticipant`,
`IHotfixCandidateRollbackHandle`, and `IHotfixCandidateRollbackActivationHandle`
interfaces have been removed, together with their legacy scope and default
Actor participant. The current publication pipeline never invoked that legacy
extension point. No obsolete declarations or compatibility adapter remain.

This is a source and binary breaking change for consumers referencing those
types. Remove their old registrations, move any intended publication effects
to `IHotfixRuntimePublicationParticipant` and its transaction lifecycle, and
rebuild the affected App and Hotfix assemblies against 0.54.0. Repository
samples and tests contain no such consumers. Existing users of the current
publication contract and standard Startup Actors need no migration.

### Publication completion and cleanup

The manager snapshot describes the generation serving new calls. Its version,
dispatch table, load time, method list and Actor hosts stay in place on failure.
`LastReloadStatus` tracks the latest reload outcome, including rejection during
loading, validation within reload, preparation or activation. A failure updates
`LastFailureMessage` and `LastFailureExceptionType`. A successful publication
clears both. Standalone validation and a clean cancellation leave this record
unchanged. The local admin operation result is tracked separately.

For version-backed activation, the built-in manager serializes the pointer
switch, source resolution, publication and any pointer restoration with direct
reloads. It checks that the resolved version matches the target and uses
runtime identity to recognize publication, including same-version reloads.
A failed final log cannot alter that outcome. A custom `IHotfixManager`
opting into version activation must serialize its other writers and advance
`DispatchTableVersion` at every publication, including same-version reloads.
The controller uses that generation and the target version for custom managers.

After a candidate becomes current, participant commit and disposal are
post-publication cleanup and cannot safely roll back the visible generation.
If that cleanup fails, the reload result and current snapshot report
`SucceededWithWarnings`, `Succeeded` remains true, and diagnostics plus
low-cardinality error logs identify the cleanup operation and transaction type.
Hotfix status surfaces expose the warning state without making readiness fail
while the published generation can still serve requests. Before publication,
activation, rollback, and disposal failures remain a failed reload; cancellation
is rethrown normally only when rollback and disposal complete cleanly.

`Reloaded` is a synchronous notification after successful publication, not a
publication veto. Subscribers run once in registration order with the same
publication result. Exceptions thrown by a subscriber, including cancellation
exceptions, do not stop subsequent subscribers or roll back the generation.
When a subscriber throws, the final result and current snapshot report
`SucceededWithWarnings`; diagnostics retain existing warnings and add observer
failures, which are included in the reload warning log. The event payload is
not rewritten or sent again to report observer failures. Validation and failed
publication do not raise this event.

Each cleanup log is isolated. A failing provider can lose a diagnostic, but
commit, reverse-order disposal, retirement and component stop still run.
If a custom exception throws while formatting its message, the diagnostic
uses the exception type and records that the message was unavailable.

Standalone validation retires its candidate after the participant callbacks
finish, including rejection and cancellation. Retirement closes new root
leases and waits for existing leases before disposing services or unloading
the assembly. Release a candidate lease inside the callback or in work that
finishes independently. A participant that waits for validation to return
or for another reload before releasing a lease would block validation.
Extensions that retained leases until the caller received its validation
result must change that lifetime before upgrading.

Candidate cleanup attempts the dispatch table, generation service provider,
and load-context unload independently. Table-owned modules are disposed in
reverse activation order even when an earlier disposal throws. Validation
cannot report success when candidate cleanup fails: diagnostics retain both
the original loading/activation error and separately identified cleanup errors.
Cancellation with cleanup failures retains the cancellation exception together
with those failures. User disposal code should tolerate partial initialization
and release its remaining resources even if one release operation fails.

Retirement follows the same cleanup rules. The publication a `HotfixManager`
holds before any generation is loaded is one process-wide shared runtime, so
publishing and shutdown retire only published generations and never that
shared runtime. An old generation's cleanup failure available before reload
returns becomes `SucceededWithWarnings`; if in-flight leases or asynchronous
disposal delay retirement, the failure is logged with its generation after
retirement finishes. The manager keeps completion signals for shutdown
without retaining the logged exception objects. A failed old generation
can be collected while its replacement continues serving calls.
Successful unload of a retired, failed-candidate, or
shutdown generation is logged at Information with the phase, version, and
source path. The already returned reload result is not rewritten, and the newly
published generation is not rolled back. Shutdown awaits pending retirement
work; current-generation cleanup failures are surfaced to its caller. Framework
cleanup does not impose a timeout on user disposal code or replace a DI
provider's own internal disposal policy.

## Contract discovery

Each `LakonaProjectRole=ServerApp` build emits a typed application marker, even
when the App owns no RPCs. A `LakonaProjectRole=Hotfix` build references exactly
one such App and records its marker in `HotfixApplicationAttribute`. Missing
or ambiguous App references produce `LAKONA20067`. The marker keeps the App
reference alive even when no Hotfix method mentions an App type.

The default host selects the entry assembly. An embedded host supplies its
ServerApp assembly explicitly. Only that assembly contributes stable binders,
generated registrations, Actor types, component State and required service
metadata. Shared RPC sources follow [the project role and direct reference rules](service-binding.md#generated-binding).
The host verifies the candidate's marker against the selected App on first
load, validation and reload. A DLL targeting a different App cannot replace
the active generation.

The compiler for `LakonaProjectRole=Hotfix` embeds
a version 1 contract manifest in the DLL as assembly attributes. The version
describes the compiler metadata format independently of BuildTag and package
generation. No application registry or extra deployment file is required.

The compiler records the accepted Actor, RPC, HTTP, lifecycle, timer, Startup
and component declarations. The loader resolves the recorded methods by module,
name and exact CLR parameter types. Before invoking any Hotfix configuration
hook, the host checks the generated bindings, required RPCs and call types,
duplicate keys, collectible type boundaries, hook signatures, component State
ownership and the local component dependency graph.

On first load, a failure here makes `BuildAsync` fail before
`[ComponentConfigureServices]` can register resources. After validation, the
host runs the local root registration hooks and builds the stable provider.
`StartAsync` takes ownership of the same assembly and binding, runs Hotfix
Startup once and checks the resulting registrations and module activation.
Validation and reload use the same binding checks and compose a candidate
without repeating root registration. Live-session compatibility and publication
still depend on the running generation. Manifest data stays with its generation.

The host requires this manifest on initial load, validation and reload. It
rejects a missing manifest, unsupported version, inconsistent entry count or
unresolved binding before executing configuration hooks. A failed reload keeps
the current generation active. A type filter on the public scanner can narrow
the declared modules only. No path discovers new entries by enumerating the DLL.

When upgrading to Game.Server 0.58.0, use Rpc.Core 0.16.14 or later. Remove
`[assembly: RpcContractAssembly(...)]` from Server.App and set the
[Shared role](service-binding.md#generated-binding) in the directly referenced
contract project. Rebuild Shared, App and Hotfix together. The paired App
identity introduced in 0.56.0 remains required even for version 1 manifests.
When embedding a host, pass
one `applicationAssembly` to `BuildAsync`. Validate and deploy the pair together.
Keep the previous host and DLL together if a rollback is needed.

The compiler and serializer share the timer argument rules for supported
scalars, collection roots, field and property traversal, cycles and depth.
The compiler checks ownership by assembly symbol. The loader checks the
actual load context, including private dependencies. Serialization also
checks runtime values and reconstruction.

## Startup configuration

Each Hotfix assembly may declare zero or one `[HotfixStartup]` class. This
class is the assembly's single composition root for
`[HotfixConfigureActors]` and `[HotfixConfigureServices]`. Split large
configurations into ordinary extension methods and call them explicitly from
that root instead of adding another startup class. If a candidate declares
multiple roots, validation reports every conflicting type in stable name order
and executes none of them, so an invalid reload cannot partially mutate its
Actor or service declarations. Assembly and type discovery are likewise
ordered by stable names; reflection metadata order is not an application
startup contract.

The compiler also enforces these declarations through `LAKONA20050`–`LAKONA20054`:
the root must be a publicly visible static non-generic class (with public,
non-generic containing types), configuration attributes require that root,
and each configuration attribute may appear on at most one method. Configuration
methods must be public static non-generic synchronous `void` methods with one
by-value `ActorHostBuilder` or `IServiceCollection` parameter respectively.
`async void` and combining both configuration attributes on one method are
rejected. Zero configuration methods and publicly visible nested roots remain
valid. Partial declarations form a single root. The loader validates both
manifest entries against the loaded root before executing either method.

Stable-service access is intentionally layered. The current generation
provider owns reloadable dependencies and resolves first; the stable root
provider supplies unshadowed process-lifetime application and framework
services. Hotfix classes declare those dependencies through constructors, and
candidate activation rejects missing dependencies before publication. This
two-provider shape reflects two real lifetimes and must not be replaced by a
duplicate stable-service allow-list.

DLL reload and `Lakona.Game.Testing.UseHotfixAssembly` share the internal
generation composition rules: Startup registrations precede generated concrete
component singletons, modules belong to a generation provider, and Actor roles
and enabled HTTP services filter the dispatch table. In-process tests resolve
the App through the Hotfix marker. A temporary collectible load of the same
DLL validates the same contracts and component graph without invoking any
configuration hooks.
The test node then uses the already loaded assembly so its generated ActorAccess
and components have the same type identity as test code. Startup runs once.
Publication, rollback and generation retirement across reloads remain
HotfixManager test responsibilities.

An admitted Hotfix call uses its generation's service provider and dispatch
table for the duration of its lease. If a reload publishes a new generation
while the call awaits, a nested framework operation inside the still-active
call can acquire its own lease on the same generation. For example, a handler
that resumes after an `await` can still resolve an Actor placement through the
generation that admitted it. Independent calls acquire the newly published
generation. The retired generation releases its resources after the last
lease ends. A task that needs to continue independently should acquire its
own lease while the parent call is active and dispose it in that task.
A copied execution context cannot acquire another lease on the retired
generation once its owning scope has ended.

Embedded managers can coexist for tests and tools. Production still uses
one node per process. A manager resolves runtime and services from its own
nearest live generation, even inside another manager's lease. Nested calls
back into the first manager stay on its pinned generation across reload.
Static dispatch uses the innermost active lease. Outside a lease it uses
`HotfixDispatch.Current`, the most recent live publisher. Stopping a manager
restores the previous live publisher if needed. An explicit
`HotfixDispatch.Replace` resets the fallback and its publisher history.

Ambient runtime lookup skips released nested scopes and resolves the nearest
still-live ancestor for the requested manager, including when another Task disposes a child lease or scopes
exit out of order. Nested lease acquisition rechecks ancestors if the selected
parent exits concurrently, before falling back to the published generation.
Dispatch and timer-scope entry use the innermost active scope across managers.
This does not grant timer execution permission to a task
escaping a completed timer callback: its captured timer execution scope remains
inactive. These rules do not revive an expired lease or extend retirement beyond
the existing lease reference count.
`HotfixRuntimeSnapshotLeaseTests` verifies cross-Task disposal with and without
execution-context flow, nested and concurrent release during reload, consistent
generation selection, and exactly-once service cleanup and load-context unloading.

Lifecycle modules declare `[HotfixLifecycle]` and implement stable lifecycle
interfaces directly. Contract methods themselves accept
`HotfixLifecycleCall<TRequest>`. The runtime resolves the generation-owned
instance by interface type (or the session-selected handler identity for
`IGameSessionLifecycle`) and calls it directly under a lease, without RPC
dispatch, method attributes, or numeric IDs. This preserves normal C# signature
checking and IDE implementation navigation. Multiple implemented lifecycle
interfaces share the module's single generation-owned instance. See the
[Session Lifecycle](../session.md#hotfix-lifecycle-contract) authoring contract.

`HotfixManager` owns every published generation through shutdown. Root-provider
disposal closes reload admission, waits for an in-progress reload and active
generation leases, retires the current dispatch table and service provider,
unloads its collectible load context, and releases the process dispatch
provider. The debug file watcher closes its signal queue and cancels its
worker on stop. Canceling a `StopAsync` wait leaves the watcher responsible for
the active reload. Both disposal methods join that cleanup, including any
cancellation callbacks, and report its failures. Prefer `DisposeAsync` during
host shutdown. Synchronous disposal blocks until cleanup ends and must run
outside the watcher's own reload and cancellation callbacks. Restart after
a completed stop uses a fresh signal queue. Disposal is terminal.

`Server.Hotfix` is a closed code assembly. Ordinary user-defined classes declare a
framework role; dependency-only helpers use `[HotfixComponent]` and are
automatically registered once per generation. DTOs, timer arguments, and
mutable state stay in stable assemblies. Pure static policy classes may remain
in Hotfix, but they may not own static fields (except constants), auto-properties,
or events.
Business exceptions directly or indirectly deriving from `System.Exception`
may stay in Hotfix without a role, including abstract exception bases. They are
created with `new`; error codes and inner exceptions are runtime data, not DI
dependencies. `LAKONA20037` excludes these types. Do not annotate them with
`[HotfixComponent]`: `LAKONA20060` asks for removal of that marker and no
component registration is generated. Runtime validation rejects the same
misuse in older binaries with removal advice, without resolving their constructor
parameters. Ordinary roleless classes and real component dependencies retain
their existing checks.
It is the paired behavior assembly of `Server.App`, not an untrusted plugin or
capability-security boundary. Revisit explicit service export only if that
trust or isolation model changes.

`Lakona.Game.Server` directly owns the Hotfix authoring and compiler interface,
with timer APIs in `Lakona.Game.Server.Hotfix.Timers`,
including the hidden `ILakonaTimerBackend` and `LakonaTimerRuntime` cooperation
types. App and Hotfix are one application split only so behavior can be
replaced: App references the framework, Hotfix references App, and the
collectible load context resolves the shared framework assembly from the
stable host. Do not introduce a separate abstractions assembly for this
interface. The timer cooperation types remain framework integration support,
not application extension points.

The stable host and collectible Hotfix load context share the host's runtime
dependency closure, including third-party libraries used by stable services.
The runtime's trusted platform assembly list identifies host assets even before
they are loaded; assemblies subsequently loaded into the default context are
also shared. Explicit shared assemblies include the framework, the selected App,
and the assemblies that own generated required service contracts.
Contract assembly identity comes from the discovered contract `Type` objects;
the runtime must not guess project names such as `Shared`, `Server.App`, or
`State.Contracts`. This keeps custom contract assembly names valid while
preventing duplicate type identities across load contexts.

Each packaged Hotfix generation carries its SDK-published runtime dependencies,
excluding byte-identical runtime assets already provided by the selected host
publish. Packaging deduplication does not replace the runtime identity policy:
older packages or non-identical copies still cannot override host dependencies.
Private dependencies resolve from that version's files and dependency manifest;
the host assembly policy takes precedence over package-local copies. Host-owned
assemblies resolve through the default context, which enforces version
compatibility. Failure to resolve a host dependency must not fall back to a
second copy in the collectible context. This preserves both type identity and
the stable service instances injected into Hotfix constructors.
Full deployment installs the same complete Hotfix payload, so a private library
does not require a redundant reference from the stable App project.

## Application HTTP

Application HTTP uses the same generation publication and lease model as RPC
binding without requiring a stable application interface:

```text
initial Hotfix HTTP manifest
  -> stable ASP.NET endpoint slot
  -> current Hotfix generation lease
  -> readonly HTTP call
  -> Hotfix handler
  -> stable response value
```

Stable code owns Kestrel, listener exposure, bounded request capture,
admission, tracing, and response writing. Hotfix owns product validation,
authorization decisions, idempotency policy, Actor calls, persistence
orchestration, route declarations, response DTOs, and response semantics.

The initial generation freezes the process-local HTTP route manifest. The
stable host assigns internal endpoint slots and later candidates bind their
typed handlers to those slots. Application code does not declare numeric HTTP
method ids. A candidate whose service names, HTTP methods, or route patterns
differ from the initial manifest is rejected and requires a process restart.

One request stays on one generation. Candidate validation rejects duplicate,
signature-mismatched, or manifest-incompatible HTTP handlers before
publication, and the previous generation remains alive until its in-flight
requests drain.
`HttpContext`, request streams, response writers, and Hotfix-defined lazy
results must not escape into Hotfix behavior. Request deadlines cancel the
stable call token cooperatively; Hotfix handlers must observe cancellation
because executing .NET code cannot be aborted safely during generation unload.

Activation is process-local. Adjacent generations may coexist across nodes
during a rolling update, so stable cross-node contracts remain compatible and
the state-owning Actor makes authoritative mutation decisions. See
[Application HTTP](../http.md).

## Actor Integration

ActorStart can accept `ActorStartCall<TArgs>` for optional stable initialization DTOs.
The lifecycle scanner validates the input declaration, and the executing generation
decodes the request into that declared type. Existing non-generic hooks remain valid
for parameterless activation. Initial data belongs to the activation attempt, not to
the Hotfix generation; reload does not rerun ActorStart or replay initialization input.

Stable Actor state and reloadable Behavior form one Actor programming model.
The complete authoring, state-access, lifecycle, Startup Actor, placement, and
timer contracts live in
[Actors and Hotfix Behavior](../actor.md).

At the Hotfix generation boundary, an accepted Actor turn acquires one dispatch
snapshot when mailbox execution begins and uses that generation for the whole
turn. Publication replaces Behavior, lifecycle, and timer dispatch without
replacing stable Actor state or changing an existing Startup Actor's affinity
identity. A Behavior change that cannot safely execute against the existing
state owner requires explicit migration or unavailability; it must not create
a parallel owner.

`[HotfixConfigureActors]` remains part of the assembly's single
`[HotfixStartup]` composition root. Its registrations participate in candidate
validation and activation before publication. Detailed registration and
placement rules are defined under
[Startup Actors](../actor.md#startup-actors).

## Component resource lifecycle

The public `LakonaGameServer.BuildAsync` entry point builds this same production
pipeline without starting or running the host. Integration tests can supply the stable
App assembly and an artifact base directory, then own Start/Stop/disposal. See
[full application host tests](../contributing/testing.md#full-application-host-tests).

[Hotfix Components](./components.md) keep replaceable node-level business logic in
Hotfix with optional root-owned State in App. The component's optional
`ComponentConfigureServices` runs after contract checks and before root Build.
Its NodeRole selects the nodes that register the resource. Root DI materializes
each factory once and releases its Hotfix delegate.
Initial activation starts the
constructor dependency graph before consumers. Reload validates the fixed set,
State binding and recorded order without rerunning hooks. Final shutdown waits
for managed generation leases, runs latest-version Stop in recorded reverse
order, then retires provider resources. Root State is disposed last.
Concurrent manager shutdown and disposal calls wait for the same cleanup and
share its result. The first caller supplies the component shutdown deadline.
A later canceled caller still joins cleanup. Disposal after completion is
idempotent, including after a reported failure. Components have no mailbox or
background-task support. Timer work stays in Actor + Behavior.
