# Packaging and Deployment

Choose the package by what the running process must replace. A full
package starts a new host. A Hotfix package supplies another generation
of behavior to an existing host.

| Change | Package and action |
| --- | --- |
| First deployment, new App build, or changed stable types and dependencies | [Pack the full server](#full-server), extract a new release directory, and start it. |
| Compatible service, Actor Behavior, or timer code | [Pack Hotfix](#hotfix-only), then [install and activate](#hotfix-installation-and-activation) on each node. |
| New route, changed component set, or initialization that runs only at startup | Plan a restart. Check [Hotfix boundaries](hotfix/architecture.md#decide-whether-to-reload-or-restart) before choosing the artifact. |
| Incompatible BuildTag | Deploy matching host and Hotfix packages into an isolated Membership environment. |

Lakona Tool and Hub both use `Lakona.ProjectSystem`. Package once in
the developer or CI workspace. Promote the same immutable artifact
to nodes with the same target platform and stable release.

## Package Identity

Two values in an archive name answer different questions.

| Part | Owner | Format | Purpose |
| --- | --- | --- | --- |
| BuildTag | Application team | 1–64 ASCII letters or digits | Which stable release can load this code? |
| Version | Packager | UTC `yyyyMMdd-HHmmssZ` | Which packaged generation should this node select? |

### BuildTag Compatibility

Set the tag in `Server/BuildTag.props`.

```xml
<Project>
  <PropertyGroup>
    <LakonaBuildTag>Release1</LakonaBuildTag>
  </PropertyGroup>
</Project>
```

`LakonaBuildTag` is case-sensitive and must match `^[A-Za-z0-9]{1,64}$`.
Symbols, whitespace, and non-ASCII letters are invalid. Both
`Server/App/Server.App.csproj` and `Server/Hotfix/Server.Hotfix.csproj` import
this one file. `LakonaBuildTag` is the only accepted property name.

Change this deployment setting only when the stable compatibility
boundary changes. Two operations check it.

- A process joining a Membership Table must match its exact BuildTag.
- A running process activating Hotfix checks the manifest against the
  stable host assembly metadata.

There are no compatibility ranges or per-Actor overrides. Different tags
require separate environments and Membership storage. Nodes with the same
tag may run different compatible Hotfix versions during rollout.

Membership metadata created before BuildTag admission has no compatibility
identity. Lakona will not guess one while live rows remain. Stop that old
cluster and start this release with fresh Membership storage (or an empty
schema) once. Later deployments with the same BuildTag can roll normally.

### Package Version

The packager reads its UTC clock to whole-second precision, for example
`20260730-153045Z`. Neither pack command accepts a version override.

Both server and Hotfix packages use Gregorian dates and ASCII digits
regardless of machine culture. Existing archive labels are unchanged.
A timestamp can repeat. Both writers stage and validate the zip before
moving it to the final path. An existing file or directory at that exact
path causes a visible failure. The writer preserves the existing target
and never invents a numeric suffix.

## Creating Packages

Run the commands from the project root. Both default to `Release` and
write to `Server/Build`. The timestamp in each canonical name is the
generated Version.

```txt
Server.Full-{BuildTag}-{Timestamp}-{RID}.zip
Server.Hotfix-{BuildTag}-{Timestamp}.zip
```

### Full Server

Build a self-contained Linux x64 server with an installed initial Hotfix.

```bash
lakona-tool server pack --runtime linux-x64
```

For a `Release1` build at 15:30:45 UTC on July 30, 2026, the result is
`Server/Build/Server.Full-Release1-20260730-153045Z-linux-x64.zip`.

`--runtime` is required. The stable publish is RID-specific and untrimmed.
Full packaging does not enable single-file publishing, NativeAOT, or Docker
image creation.

### Hotfix Only

After editing compatible Hotfix code, publish a later generation against
the same stable release.

```bash
lakona-tool hotfix pack
```

For example, a build at 16:15 UTC produces
`Server/Build/Server.Hotfix-Release1-20260730-161500Z.zip`. The
[activation example](#hotfix-installation-and-activation) uses this
second version to update the full package above.

| Option | `server pack` | `hotfix pack` |
| --- | --- | --- |
| `--project` | Stable host, default `Server/App/Server.App.csproj` | Hotfix project, default `Server/Hotfix/Server.Hotfix.csproj` |
| `--hotfix-project` | Initial Hotfix, default `Server/Hotfix/Server.Hotfix.csproj` | Use `--project` for the Hotfix project. |
| `--configuration` | `Release` | `Release` |
| `--output` | `Server/Build` | `Server/Build` |

### Lakona Hub

Lakona Hub exposes the same operation from the **Package** button beside
**Open server**. Its BuildTag field immediately saves each valid edit to
`Server/BuildTag.props`. Invalid input preserves the last saved value. Invalid
input or a save failure blocks packaging. Editing is disabled during packaging.
Select the artifact output directory (default `Server/Build`). Hub generates
the version automatically.

### Publish Outputs and Dependencies

Hotfix packaging uses a fresh, framework-dependent SDK publish output and
includes its resolved runtime dependencies, publish content, satellite assemblies,
and native assets with their relative paths. Dependencies used only by Hotfix
need not be referenced by App. These files live with each Hotfix version and
are covered by its checksums, both in standalone Hotfix packages and in full
packages. Before writing the Hotfix payload, tooling reads the host's published
dependency manifests and omits runtime assets and their symbols/host metadata
when the same relative path has identical contents in both publishes. This covers
managed dependencies, satellite resources, and native assets without deleting
ordinary publish content or different files which happen to share a name.
Full packaging reuses its host publish and publishes Hotfix for the same RID.
Standalone Hotfix packaging first publishes the selected App to a temporary
framework-dependent directory using the same configuration. That App dependency
baseline must match the deployed stable host. Changing it requires a full release.
The Hotfix dependency manifest remains intact so private dependencies can resolve.
Shared host and contract assemblies still resolve through the runtime's
host assembly policy, including the host's third-party runtime dependencies.
Package-local copies never override host-owned assemblies. A missing or
incompatible host dependency fails loading instead of creating a second type
identity. Hotfix-only dependencies remain local to their reloadable generation.

Hub and Tool launch build child processes without a separate console
window. Packaging disables persistent build servers and MSBuild node
reuse so redirected output pipes close on exit. Retained worker handles
can otherwise leave a command waiting indefinitely on Linux.

## Full Package Layout

The zip root is directly executable after extraction. Linux full packages
store Unix execute permissions for the native app host and the bundled
`createdump` utility, including when the ZIP is built on Windows. Extract with
a tool that restores Unix permissions, such as Linux `unzip`.

```txt
Server.App
Server.App.dll
*.dll
*.json
lakona-server.json
hotfix/
  current.txt
  versions/
    20260730-153045Z/
      Server.Hotfix.dll
      Server.Hotfix.pdb
      Server.Hotfix.deps.json
      hotfix.json
      checksums.sha256
      READY
```

### Manifests and Integrity Checks

Platform-specific and optional publish files may differ. The stable manifest
records the package version, UTC build time, RID, configuration, entry
assembly, BuildTag, initial Hotfix version, and producing tool version. Both
server and Hotfix manifests record the CLI or Hub assembly's full informational
version in `toolVersion`, including commit metadata when available. The value records
provenance. It does not affect deployment compatibility. Direct packager callers
can supply their application assembly to `LakonaProjectPackager`. The parameterless
constructor retains its legacy shared-component version behavior. The initial
Hotfix manifest and stable manifest must have the same BuildTag.

`current.txt` names an existing version directory, and `READY` is written only
after validation completes. Full-package validation verifies the entry
assembly, manifests, checksums, active Hotfix version, BuildTag agreement,
and the packaged Hotfix configuration.

### Development Watcher

`server pack` changes `Lakona:Hotfix:DebugWatcher` from `On` to `Off` in
the staged copy of `appsettings.json`. The source project and the original
publish output keep their development settings. Omitting the setting uses the
runtime default `Off`. An environment file that enables the watcher, ambiguous
keys, or invalid switch values prevent packaging. Remove the conflicting value
or use `Off`. If an environment variable or command-line argument enables the
watcher after deployment, the host detects `lakona-server.json` and fails before
loading a loose DLL. Use the development build for file watching.

## Runtime Configuration

Extract the full package into a new release directory. Keep the last
working directory until the rollout is accepted. On Linux, run the
following command from the extracted directory to select the node's
environment.

```bash
DOTNET_ENVIRONMENT=battle1 ./Server.App
```

The host reads `appsettings.json`, then
`appsettings.{Environment}.json`, then environment variables, then command-line
arguments. Keep ordinary node topology in centrally managed environment files
or configuration-management templates. Keep secrets in the deployment
platform's secret store or protected environment injection, never in the
package or repository.

Process supervision is separate from packaging. `systemd` is the recommended
Debian service supervisor. Hotfix activation leaves the service running. Stable-host
replacement can switch the release directory and restart the unit. If another supervisor is chosen, it must provide equivalent
restart policy, logging, shutdown, and boot behavior.

PostgreSQL, MySQL, and Redis are external infrastructure whether they store
application data or Lakona Membership. Their topology, backup, persistence,
security, and lifecycle remain outside Lakona package artifacts. A three-node
Lakona deployment may select any matching Membership Adapter or use separate
stores for Membership and business data, but those services must be operated
and validated independently.

Enable local admin and health routes in
[management HTTP configuration](configuration.md#management-http) if
using the workflow below. Verify [readiness](guardrails.md#readiness-scope)
before serving traffic. For per-process logs, metrics, traces, dashboards,
and alerts, see [cluster monitoring](observability.md#opentelemetry-setup).

## Hotfix Installation and Activation

Copy the Hotfix zip to the target node using the normal deployment
system. The CLI provides no remote upload or cluster-wide rollout command.
The following steps assume the running server reads
`/srv/agar/current/hotfix/current.txt` and serves the local admin routes
on `http://127.0.0.1:20080`.

| Operation | What changes |
| --- | --- |
| Install | Publishes a verified directory under `hotfix/versions/`. Traffic is unaffected. |
| Activate | Validates the installed package and selects its generation on this process. |
| Status | Reads the selected versions, loaded generation, and operation diagnostics. |
| Rollback | Activates the version named by `previous.txt`. |

### Install the Archive

`--root` defaults to `hotfix` relative to the current directory. Point it
at the running deployment's Hotfix store. The path below assumes the zip
has already been copied into the working directory.

```bash
lakona-tool hotfix install \
  Server.Hotfix-Release1-20260730-161500Z.zip \
  --root /srv/agar/current/hotfix
```

Each install extracts into its own directory under `hotfix/staging/`, checks
the manifest and SHA-256 checksums, then creates `READY` as its last file.
A single directory rename publishes the complete tree under `hotfix/versions/`.
Keep staging and versions on the same filesystem. A canceled or failed attempt
cleans up its own staging directory. A process crash can leave an unreferenced
staging directory. Retry the install with a fresh staging directory.

Concurrent installers that find the version already published use the same
checks as a reinstall. The installed tree must contain `READY`, its checksum
list must match the incoming package, and every file must pass verification.
A mismatch leaves the existing directory intact. To replace a damaged tree,
stop the affected node, move that specific version outside the installation
root for investigation and reinstall the original archive before restarting.
Installation never changes the active pointer.

The package root reserves `hotfix.json` and `checksums.sha256` for the packager
and `READY` for the installer, including case variants. Nested application
assets such as `data/READY` are ordinary checksummed files.

### Check and Activate

Status, activation, and rollback use a running node's HTTP admin routes.
The CLI accepts only loopback server URLs. Activation and rollback require
a host that reads `current.txt` from the same store. A development host
loading a loose DLL cannot switch package versions this way.

```bash
lakona-tool hotfix status --server http://127.0.0.1:20080
```

Read `currentPointerVersion` before activating. If the node still selects
the original `20260730-153045Z` release, guard against another deployment
changing it between the check and activation.

```bash
lakona-tool hotfix activate 20260730-161500Z \
  --expected-current-version 20260730-153045Z \
  --server http://127.0.0.1:20080
```

`--expected-current-version` is optional. A supplied value must be
nonblank. A mismatch stops activation before package validation. Missing
values (including `--server`), repeated or unknown options, and extra
positional arguments cause a usage error and exit code 1 before contacting
the node. One option cannot serve as another option's value.

### Verify Publication

Run `hotfix status` again. Check `currentPointerVersion` and
`loadedVersion` against `20260730-161500Z`. Expect `previousPointerVersion`
to name `20260730-153045Z`. Review `lastOperationWarnings`, check
readiness, and run an application smoke test. The selected version on disk
and the loaded version in memory answer different questions.

| If activation is interrupted or repeated | What to expect |
| --- | --- |
| The target matches both `current.txt` and the published version | After checking the optional precondition, package integrity, and BuildTag, activation returns success without loading a validation candidate, republishing, or changing either pointer. |
| The target matches `current.txt` but the runtime differs | Activation validates and reloads the target, preserving `previous.txt`. |
| A different version fails or is canceled before publication | The node restores the pointers it changed. |
| Publication succeeds but the caller loses the status response | The new runtime and rollback target remain in place. Check status before retrying. |

The precondition compares against the **current pointer**, so a retry
with the old expected version can fail even after a successful update.
An already active version remains idempotent regardless of `OperationId`.
To deliberately reload the selected generation, use the explicit
`POST /_lakona/hotfix/reload` admin operation.

### Roll Back if Necessary

If verification fails, stop the rollout. To return this node to the
previous version, run the rollback command and check its status.

```bash
lakona-tool hotfix rollback --server http://127.0.0.1:20080
lakona-tool hotfix status --server http://127.0.0.1:20080
```

Rollback uses the same activation path. A change of version writes
the old `current.txt` value to `previous.txt`. A second rollback can
therefore switch back to the version just rejected. If no previous
version exists, install and activate a known-good version explicitly.
For a stable-host rollback, switch back to the previous full release
directory and restart the service.

### Diagnose an Operation

Expected activation, rollback, and reload failures return HTTP 400 with an
`error` message and a structured `diagnostic`. Its `code`, `stage`
(`request`, `package`, `validation`, or `reload`), `candidateVersion`, `message`,
`remediation`, and `diagnostics` explain the failed attempt. `correlationId`
matches the Hotfix admin warning in server logs. Stages identify the admin
operation boundary. `reload` includes loading and publication failures.

The CLI prints these details, including `loadedVersion` and `dispatchTableVersion`
when supplied, and exits with code 1. The dispatch generation distinguishes
repeated reloads of one version. A dependency cycle retains its type chain.
A BuildTag mismatch identifies both tags and directs the operator to build
against the running stable release or deploy a matching full package.
Unrecognized responses from older servers retain their original body.

A failed warning sink preserves the HTTP 400 and its correlation ID in status.
For unexpected management failures before the response starts, the host returns
HTTP 500 with `MANAGEMENT_ENDPOINT_FAILED`, stage `management`, and a correlation
ID. Only the server log receives the exception, when logging is available.
Check status before retrying. Transport errors, canceled requests and responses
already in progress stay under the HTTP server's control.

`GET /_lakona/hotfix/status` adds `activeOperation` only during an admin
operation. Its controller-local `sequence` increases for each admitted request.
`kind` is `activate`, `rollback` or `reload`. The `phase` identifies request
checks, package checks, validation, reload or pointer restoration
(`request`, `package`, `validation`, `reload`, `restore`). `targetVersion` is
present when known. A reload can show the target pointer alongside an older
loaded generation until publication. Poll again after the operation ends.
Status samples both pointers together with respect to this controller's writes.
Long-running validation and publication leave status available. External file
edits and independent processes do not participate in this synchronization.

`lastReloadStatus` records the most recent reload result. A rejection leaves the
serving generation intact. Standalone validation and clean cancellation preserve
that result. `loadedVersion` and `dispatchTableVersion` describe the published generation at the time of the diagnostic. They do not establish health.
`lastOperationFailure` retains the latest expected admin failure in this
process, including validation failures that leave the manager snapshot
unchanged. A successful activation, rollback, or reload clears it.

`lastOperationWarnings` carries dependency coverage warnings and other
diagnostics from validation and reload. A successful operation can leave
opaque factories unchecked. Test those paths before proceeding. A later
expected failure clears warnings. A new publication replaces them. An
already-active confirmation can retain the earlier warnings. These fields
provide neither persistent history nor a watcher-attempt log.

## Three-Node Rollout

Use a rolling update only within the same BuildTag and with compatible
adjacent generations. Node-specific settings and secrets stay outside
the artifact. Verify the artifact checksum in the deployment system,
then update one node at a time.

1. Drain new traffic from the node.
2. Extract the full package to a versioned directory or install the
   Hotfix archive into the existing release.
3. For a full deployment, switch the `current` link atomically and start
   the replacement host. For Hotfix, activate the installed version
   through loopback.
4. Verify the published version, readiness, and application behavior.
   On failure, stop and roll back before continuing.
5. Return the node to traffic and repeat with the same artifact on the
   remaining nodes.

Retain the previous stable directory and Hotfix version until the
rollout is accepted. For the effect of a host restart on connected
clients, see [Reconnection and State Loss](cluster.md#reconnection-and-state-loss).
