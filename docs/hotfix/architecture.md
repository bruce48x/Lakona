# Hotfix Architecture

A room can keep its players, score, and timers while the server loads
a new scoring rule. The Actor turn already running finishes with the
old rule. A turn that starts after publication uses the new one against
the same room state.

Lakona replaces behavior one **generation** at a time. A generation
contains the loaded Hotfix assembly, its service provider, and the
dispatch table that binds application entry points to that code. Each
process publishes its own generation and keeps older ones alive while
calls still use them.

## Boundaries

| Project | What belongs here |
| --- | --- |
| `Shared` | Shared RPC and callback contracts, named IDs, and DTOs |
| `Server.App` | Stable Actor state, component State, Actor and timer DTOs, host wiring, process services, App-local RPC contracts, and generated RPC binders |
| `Server.Hotfix` | RPC implementations, HTTP declarations and handlers, lifecycle modules, `[HotfixComponent]` helpers, `[HotfixBehaviorOf]` methods, `[ActorStart]`, `[ActorStop]`, and timer callbacks |

### Decide Whether to Reload or Restart

| Change | What to do |
| --- | --- |
| Change an existing service, Behavior, or timer callback | Reload a compatible Hotfix. Existing state and in-flight calls keep their lifetimes. |
| Replace a generation-local dependency | Register it in `[HotfixConfigureServices]` and reload. |
| Change a root registration or initialization performed by component Start | Restart the node to run that code again. |
| Add or remove a local component, change its identity, or change an exposed HTTP route | Restart to establish a new component set or route manifest. |
| Change stable state types, a required RPC contract, or a host dependency | Rebuild the affected stable projects and Hotfix together. Deploy the matching host and Hotfix. |
| Remove a session lifecycle handler still in use | End the affected sessions and let pending expiry callbacks finish before publishing the change. |

`LakonaBuildTag` is the compatibility boundary shared by the host,
Hotfix package, and cluster Membership store. A Hotfix `Version` identifies
one package generation. Nodes with the same BuildTag may temporarily run
different compatible versions. See [Packaging and Deployment](../deployment.md)
for package identity, installation, activation, rollback, and rollout.

### Code and State Ownership

Generated `Server.App` grants internal access only to its paired
`Server.Hotfix` assembly. This exception to the no-friend rule lets
Behavior methods operate on internal Actor state without exposing mutable
state through public APIs. Keep framework packages, tests, and additional
application assemblies out of that grant. The paired assembly grant and
Hotfix analyzer provide the access model. Lakona defines no framework
friend attribute.

`Server.Hotfix` is a closed code assembly. Each ordinary application class
declares a role. Use `[HotfixComponent]` for a dependency-only helper.
Keep DTOs that cross generations, timer arguments, and mutable state in
stable assemblies. Pure static policy classes may stay in Hotfix but
cannot own static fields other than constants, auto-properties, or events.

Business exceptions derived directly or indirectly from `System.Exception`
can stay in Hotfix without a role, including abstract exception bases.
Construct them with `new`. Codes and inner exceptions are runtime data.
`LAKONA20037` excludes exception types. `LAKONA20060` asks you to remove
`[HotfixComponent]` from an exception. No registration is generated.
Runtime validation rejects the same misuse in older binaries without
resolving exception constructor parameters. Ordinary roleless classes
and real component dependencies retain their usual checks.

The two assemblies are trusted parts of one application. Loading code
into a collectible context does not isolate untrusted plugins or tenants.
Revisit explicit service exports if the trust model changes.

## Contract Discovery

### Pair the App and Hotfix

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

### Validate the Manifest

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

The host requires this manifest on initial load, validation and reload. It
rejects a missing manifest, unsupported version, inconsistent entry count or
unresolved binding before executing configuration hooks. A failed reload keeps
the current generation active. A type filter on the public scanner can narrow
the declared modules only. No path discovers new entries by enumerating the DLL.

The compiler and serializer share the timer argument rules for supported
scalars, collection roots, field and property traversal, cycles and depth.
The compiler checks ownership by assembly symbol. The loader checks the
actual load context, including private dependencies. Serialization also
checks runtime values and reconstruction.
See [timer argument contracts](../actor.md#timer-argument-contracts).

## Startup Configuration

### Host Build and First Start

On first load, a failure here makes `BuildAsync` fail before
`[ComponentConfigureServices]` can register resources. After validation, the
host runs the local root registration hooks and builds the stable provider.
`StartAsync` takes ownership of the same assembly and binding, runs Hotfix
Startup once and checks the resulting registrations and module activation.
Validation and reload use the same binding checks and compose a candidate
without repeating root registration. Live-session compatibility and publication
still depend on the running generation. Manifest data stays with its generation.

The initial binding is retained between Build and Start. A version
pointer change during that interval cannot substitute a different DLL.
Disposing a built host without starting it unloads the prepared assembly.

### One Composition Root per Assembly

Each Hotfix assembly may declare zero or one `[HotfixStartup]` class. This
class is the assembly's single composition root for
`[HotfixConfigureActors]` and `[HotfixConfigureServices]`. Split large
configurations into ordinary extension methods and call them explicitly from
that root instead of adding another startup class. If a candidate declares
multiple roots, validation reports every conflicting type in stable name order
and executes none of them, so an invalid reload cannot partially mutate its
Actor or service declarations. Assembly and type discovery are likewise
ordered by stable names. Reflection metadata order is not an application
startup contract.

The compiler also enforces these declarations through `LAKONA20050`–`LAKONA20054`.
The root must be a publicly visible static non-generic class (with public,
non-generic containing types), configuration attributes require that root,
and each configuration attribute may appear on at most one method. Configuration
methods must be public static non-generic synchronous `void` methods with one
by-value `ActorHostBuilder` or `IServiceCollection` parameter respectively.
`async void` and combining both configuration attributes on one method are
rejected. Zero configuration methods and publicly visible nested roots remain
valid. Partial declarations form a single root. The loader validates both
manifest entries against the loaded root before executing either method.

The [Godot chat startup](../../samples/Game.Godot.Chat/Server/Hotfix/HotfixStartup.cs)
registers a Startup Actor from this root.

### Which Registrations Run Again

| Entry point | When it runs | Owner |
| --- | --- | --- |
| App `AddServices` | Host build | Stable root |
| `[ComponentConfigureServices]` | Once at host build for eligible components, after App registration | Stable root |
| `[HotfixConfigureServices]` | Composition of a generation, including validation | Generation provider |
| `[HotfixConfigureActors]` | Composition of a generation, including validation | Candidate Actor declarations |
| `[ComponentStart]` | Initial activation only | The component starts resources held in stable State or root DI |

The generation provider resolves constructor dependencies first. The
stable provider supplies unshadowed framework and application services.
Missing dependencies fail activation before publication. Each provider
owns a different lifetime. A second stable-service allow-list would
duplicate root registration. See [service dependencies](service-binding.md#hotfix-service-dependencies)
and [stable component registration](components.md#stable-service-registration).

## Validation and Publication

### Candidate Pipeline

`HotfixManager` loads the candidate and constructs its provider and
dispatch table before any request can select it. Validation exercises
binding, module activation, typed delegates, component compatibility,
live-session selections, and publication participants. It disposes the
candidate without starting components or publishing it. Keep constructors
free of work that belongs in lifecycle hooks.

A reload repeats the checks against current state. Validation success
cannot reserve a later publication.

1. Validate the candidate and ask each
   `IHotfixRuntimePublicationParticipant` registered in the stable host
   to prepare an `IHotfixRuntimePublicationTransaction`.
2. Enter the candidate scope. On first activation, start eligible
   components. Activate each transaction. Startup Actors use this
   protocol and record which Actors the candidate created.
3. Recheck session handler identities and publish the provider and
   dispatch table together. Only now can ordinary calls select them.
4. Commit and dispose the transactions. Retire the previous generation
   when its leases drain. Notify `Reloaded` subscribers on success.

The manager checks the rollback deadline and resolves the candidate dispatch
scope's timer backend before the first participant reserves resources.
Preparation keeps its existing caller context. Activation and rollback enter
the candidate with the same resolved dependencies. If the candidate is already
closed, rollback cannot run against the serving generation. Transaction
disposal and candidate retirement still proceed independently. Cancellation
uses the same cleanup order and preserves failures alongside the cancellation.

On failure before publication, roll back prepared transactions, including
candidate-created Actors, unwind initial component activation, and clean
up the candidate. An existing generation stays visible. Failure of first
activation prevents startup.

### Interpret the Result

| Observation | What is serving requests? |
| --- | --- |
| Validation succeeds, possibly with dependency coverage warnings | The current generation is unchanged. |
| Candidate preparation or activation fails | The previous generation remains current. Inspect both the initial error and any cleanup failures. |
| Reload returns `Succeeded` | New calls use the published generation. |
| Reload returns `SucceededWithWarnings` | Publication succeeded. Inspect warnings before taking further action. Retrying as though nothing changed can repeat work. |

After a candidate becomes current, participant commit and disposal are
post-publication cleanup and cannot safely roll back the visible generation.
If that cleanup fails, the reload result and current snapshot report
`SucceededWithWarnings`, `Succeeded` remains true, and diagnostics plus
low-cardinality error logs identify the cleanup operation and transaction type.
Hotfix status surfaces expose the warning state without making readiness fail
while the published generation can still serve requests. Activation,
rollback, and disposal errors before publication fail the reload. Cancellation
propagates normally only when rollback and disposal complete cleanly.

`Reloaded` runs synchronously after publication. It cannot veto the change.
Subscribers run once in registration order with the same publication result. Exceptions thrown by a subscriber, including cancellation
exceptions, do not stop subsequent subscribers or roll back the generation.
When a subscriber throws, the final result and current snapshot report
`SucceededWithWarnings`. Diagnostics retain existing warnings and add observer
failures, which are included in the reload warning log. The event payload is
not rewritten or sent again to report observer failures. Validation and failed
publication do not raise this event.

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

## Execution Across a Reload

### Generation Leases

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
Runtime snapshots and services use manager-specific lookup.
Dispatch and timer-scope entry use the innermost active scope across managers.
This does not grant timer execution permission to a task
escaping a completed timer callback. Its captured execution scope remains
inactive. These rules do not revive an expired lease or extend retirement beyond
the existing lease reference count.

### Actor Integration

At the Hotfix generation boundary, an accepted Actor turn acquires one dispatch
snapshot when mailbox execution begins and uses that generation for the whole
turn. Publication replaces Behavior, lifecycle, and timer dispatch without
replacing stable Actor state or changing an existing Startup Actor's affinity
identity. A Behavior change that cannot safely execute against the existing
state owner requires explicit migration or unavailability. Never create a
parallel owner.

`[ActorStart]` can accept `ActorStartCall<TArgs>` for stable initialization
DTOs. The scanner validates the declaration and the executing generation
decodes the argument. Parameterless activation retains the non-generic
hook. The input belongs to an activation attempt. Reload neither reruns
`[ActorStart]` nor replays its input.

`[HotfixConfigureActors]` registrations participate in validation and
activation. See [Actors and Hotfix Behavior](../actor.md) for state
access, lifecycle, and timers, and [Startup Actors](../actor.md#startup-actors)
for registration and placement.

### RPC and Lifecycle Modules

A [generated RPC binding](service-binding.md#generated-binding) adapts
a shared request to a typed App call and invokes the generation's
implementation. Lifecycle interfaces already carry their call values.

Lifecycle modules declare `[HotfixLifecycle]` and implement stable lifecycle
interfaces directly. Contract methods themselves accept
`HotfixLifecycleCall<TRequest>`. The runtime resolves the generation-owned
instance by interface type (or the session-selected handler identity for
`IGameSessionLifecycle`) and calls it directly under a lease, without RPC
dispatch, method attributes, or numeric IDs. This preserves normal C# signature
checking and IDE implementation navigation. Multiple implemented lifecycle
interfaces share the module's single generation-owned instance. See the
[Session Lifecycle](../session.md#hotfix-lifecycle-contract) authoring contract.

### Application HTTP

Application HTTP uses the same generation publication and lease model as RPC
binding without requiring a stable application interface.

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

The initial generation freezes the local HTTP manifest. Later candidates
must bind compatible typed handlers to the existing slots. Duplicate,
signature-mismatched, and manifest-incompatible routes fail validation.
Changing service names, HTTP methods, or route patterns requires restart.
The host assigns slots without application-defined numeric method IDs.

Keep `HttpContext`, request streams, and writers in the stable host.
Handlers must return materialized responses and observe cancellation.
A deadline cannot abort executing .NET code or release its lease early.
Each node activates independently during rollout. Keep cross-node
contracts compatible and let the state-owning Actor decide mutations.
See [Application HTTP](../http.md#generation-semantics).

### Component Resource Lifecycle

[Hotfix Components](components.md) own node-local business operations.
A component may keep data or resource handles in root-owned State.
The first host build materializes stable factories once and releases
their Hotfix delegates. Dependencies start before consumers. Reload
checks the effective component set, State binding, and recorded order
without rerunning Start or Stop. The latest implementation runs Stop
in reverse recorded order after leases drain, before provider cleanup
and root disposal. Components have no mailbox or background-task
support. Use Actor timers for scheduled work.

## Assembly Identity and Loading

`Lakona.Game.Server` owns the Hotfix authoring and compiler interface.
App references the framework. Hotfix references App. The collectible
context resolves the framework assembly from the stable host. Keep this
interface in the server package. The hidden `ILakonaTimerBackend` and
`LakonaTimerRuntime` types in `Lakona.Game.Server.Hotfix.Timers` support
framework integration and provide no application extension points.

The stable host and collectible Hotfix load context share the host's runtime
dependency closure, including third-party libraries used by stable services.
The runtime's trusted platform assembly list identifies host assets even before
they are loaded. Assemblies subsequently loaded into the default context are
also shared. Explicit shared assemblies include the framework, the selected App,
and the assemblies that own generated required service contracts.
Contract assembly identity comes from the discovered contract `Type` objects.
The runtime must not guess project names such as `Shared`, `Server.App`, or
`State.Contracts`. This keeps custom contract assembly names valid while
preventing duplicate type identities across load contexts.

Each packaged Hotfix generation carries its SDK-published runtime dependencies,
excluding byte-identical runtime assets already provided by the selected host
publish. Packaging deduplication does not replace the runtime identity policy.
Older packages or non-identical copies still cannot override host dependencies.
Private dependencies resolve from that version's files and dependency manifest.
The host assembly policy takes precedence over package-local copies. Host-owned
assemblies resolve through the default context, which enforces version
compatibility. Failure to resolve a host dependency must not fall back to a
second copy in the collectible context. This preserves both type identity and
the stable service instances injected into Hotfix constructors.
Full deployment installs the same complete Hotfix payload, so a private library
does not require a redundant reference from the stable App project.

## Publication Completion and Cleanup

### Candidate and Generation Disposal

Candidate cleanup attempts the dispatch table, generation service provider,
and load-context unload independently. Table-owned modules are disposed in
reverse activation order even when an earlier disposal throws. Validation
cannot report success when candidate cleanup fails. Diagnostics retain both
the original loading/activation error and separately identified cleanup errors.
Cancellation with cleanup failures retains the cancellation exception together
with those failures. User disposal code should tolerate partial initialization
and release its remaining resources even if one release operation fails.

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

Retirement follows the same cleanup rules. The publication a `HotfixManager`
holds before any generation is loaded is one process-wide shared runtime, so
publishing and shutdown retire only published generations and never that
shared runtime. An old generation's cleanup failure available before reload
returns becomes `SucceededWithWarnings`. If in-flight leases or asynchronous
disposal delay retirement, the failure is logged with its generation after
retirement finishes. The manager keeps completion signals for shutdown
without retaining the logged exception objects. A failed old generation
can be collected while its replacement continues serving calls.
Successful unload of a retired, failed-candidate, or
shutdown generation is logged at Information with the phase, version, and
source path. The already returned reload result is not rewritten, and the newly
published generation is not rolled back. Shutdown awaits pending retirement work. Current-generation
cleanup failures reach the shutdown caller. The framework imposes no
timeout on user disposal code and preserves the DI provider's own
disposal policy.

### Host Shutdown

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

Concurrent manager shutdown and disposal calls wait for the same cleanup and
share its result. The first caller supplies the component shutdown deadline.
A later canceled caller still joins cleanup. Disposal after completion is
idempotent, including after a reported failure.

## Testing

The public `LakonaGameServer.BuildAsync` entry point builds this same production
pipeline without starting or running the host. Integration tests can supply the stable
App assembly and an artifact base directory, then own Start/Stop/disposal. See
[full application host tests](../contributing/testing.md#full-application-host-tests).

DLL reload and `Lakona.Game.Testing.UseHotfixAssembly` share the internal
generation composition rules. Startup registrations precede generated concrete
component singletons, modules belong to a generation provider, and Actor roles
and enabled HTTP services filter the dispatch table. In-process tests resolve
the App through the Hotfix marker. A temporary collectible load of the same
DLL validates the same contracts and component graph without invoking any
configuration hooks.
The test node then uses the already loaded assembly so its generated ActorAccess
and components have the same type identity as test code. Startup runs once.
Publication, rollback and generation retirement across reloads remain
HotfixManager test responsibilities.

`HotfixRuntimeSnapshotLeaseTests` verifies cross-Task disposal with and without
execution-context flow, nested and concurrent release during reload, consistent
generation selection, and exactly-once service cleanup and load-context unloading.

## Upgrade Notes

### Upgrading to Game.Server 0.58.0

Use Rpc.Core 0.16.14 or later. Remove
`[assembly: RpcContractAssembly(...)]` from Server.App and set the
[Shared role](service-binding.md#generated-binding) in the directly referenced
contract project. Rebuild Shared, App and Hotfix together. The paired App
identity introduced in 0.56.0 remains required even for version 1 manifests.
When embedding a host, pass one `applicationAssembly` to `BuildAsync`. Validate and deploy the pair together.
Keep the previous host and DLL together if a rollback is needed.

### Upgrading to Game.Server 0.54.0

The unused `IHotfixCandidateRollbackParticipant`,
`IHotfixCandidateRollbackHandle`, and `IHotfixCandidateRollbackActivationHandle`
interfaces have been removed, together with their legacy scope and default
Actor participant. The current publication pipeline never invoked that legacy
extension point. No obsolete declarations or compatibility adapter remain.

This is a source and binary breaking change for consumers referencing those
types. Remove their old registrations, move any intended publication effects
to `IHotfixRuntimePublicationParticipant` and its transaction lifecycle, and
rebuild the affected App and Hotfix assemblies against 0.54.0. Existing users of the current
publication contract and standard Startup Actors need no migration.
