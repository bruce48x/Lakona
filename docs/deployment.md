# Packaging and Deployment

Packaging build and publish commands disable persistent build servers and
MSBuild node reuse. This ensures their redirected output pipes close when the
command exits, including on Linux where retained worker handles can otherwise
leave packaging waiting indefinitely.

## Purpose

This document defines Lakona server packaging, package identity, artifact
layout, installation, activation, rollback, and multi-node rollout. Tooling and
Hotfix architecture documents link here instead of duplicating these
contracts.

Lakona produces two deployment artifacts:

- a **full package** for a first deployment or stable-host replacement;
- a **Hotfix package** for updating reloadable server behavior.

Packaging is implemented by `Lakona.ProjectSystem` and exposed through both
`lakona-tool` and Lakona Hub. Hub and Tool must not implement different package
rules.

## Package Identity

Package identity has two independent parts:

| Part | Owner | Format | Purpose |
| --- | --- | --- | --- |
| BuildTag | user | 1–64 ASCII letters or digits | Declares stable App/Hotfix compatibility |
| Version | tooling | UTC `yyyyMMdd-HHmmssZ` | Uniquely identifies one packaging attempt |

The user configures only the broad compatibility identity in
`Server/BuildTag.props`:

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

`Server/BuildTag.props` is a deployment compatibility control, not one of the
routine code-editing areas in a generated project. Change it only when the
stable App and Hotfix compatibility boundary deliberately changes.

The package version is generated automatically from the packaging process's
UTC clock, to whole-second precision. Both server and hotfix packages use
Gregorian dates and ASCII digits regardless of the machine's culture.
Existing archive labels are unchanged. Users do not configure it and the pack
commands do not accept a package-version option. For example:

```txt
20260730-153045Z
```

BuildTag changes are deliberate compatibility boundaries. It is checked twice:

- a server process cannot join a Membership Table whose exact BuildTag differs;
- a running process cannot activate a Hotfix whose manifest BuildTag differs
  from the stable host's assembly metadata.

There are no compatibility ranges or per-Actor overrides. Nodes with different
BuildTags must run in separate environments and use separate Membership storage.
The generated package Version is not this boundary: different package or
Hotfix versions may coexist during a rolling update when the BuildTag is equal.

Membership metadata created before BuildTag admission has no compatibility
identity. Lakona will not guess one while live rows remain. Stop that old
cluster and start this release with fresh Membership storage (or an empty
schema) once; later deployments with the same BuildTag can roll normally.

## Creating Packages

The default output directory for both commands is `Server/Build`.

Canonical names are:

```txt
Server.Full-{BuildTag}-{Timestamp}-{RID}.zip
Server.Hotfix-{BuildTag}-{Timestamp}.zip
```

Create a complete, self-contained Linux x64 package:

```bash
lakona-tool server pack --runtime linux-x64
```

The full package is RID-specific, untrimmed, and contains the published stable
host plus an installed initial Hotfix:

```txt
Server/Build/Server.Full-Release1-20260730-153045Z-linux-x64.zip
```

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
Full packaging reuses its host publish and publishes Hotfix for the same RID;
standalone Hotfix packaging first publishes the selected App to a temporary
framework-dependent directory using the same configuration. That App dependency
baseline must match the deployed stable host; changing it requires a full release.
The Hotfix dependency manifest remains intact so private dependencies can resolve.
Shared host and contract assemblies still resolve through the runtime's
host assembly policy, including the host's third-party runtime dependencies.
Package-local copies never override host-owned assemblies; a missing or
incompatible host dependency fails loading instead of creating a second type
identity. Hotfix-only dependencies remain local to their reloadable generation.

`--runtime` is required. `--configuration` defaults to `Release`;
`--project`, `--hotfix-project`, and `--output` may override their defaults.
The full-package path defaults to `Server/App/Server.App.csproj`, and the
initial Hotfix path defaults to `Server/Hotfix/Server.Hotfix.csproj`.
Publishing is always self-contained and does not enable trimming, single-file,
NativeAOT, or Docker image creation.

Create a follow-up Hotfix package:

```bash
lakona-tool hotfix pack
```

The output name identifies the artifact kind and BuildTag:

```txt
Server/Build/Server.Hotfix-Release1-20260730-153045Z.zip
```

Lakona Hub exposes the same operation from the **Package** button beside
**Open server**. Its BuildTag field immediately saves each valid edit to
`Server/BuildTag.props`. Invalid input preserves the last saved value; invalid
input or a save failure blocks packaging. Editing is disabled during packaging.
The dialog lets the user select the artifact output directory (defaulting to
`Server/Build`), and does not ask for a package version. The shared ProjectSystem
packager starts build child processes without creating a separate console
window, whether packaging is initiated by Hub or `lakona-tool`.

Both writers stage and validate the zip before moving it to its final path. If
that exact file or directory already exists, packaging fails, preserves the
existing target, and does not overwrite it or invent a numeric suffix. A
whole-second timestamp collision is therefore visible instead of ambiguous.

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

Platform-specific and optional publish files may differ. The stable manifest
records the package version, UTC build time, RID, configuration, entry
assembly, BuildTag, initial Hotfix version, and producing tool version. Both
server and Hotfix manifests record the CLI or Hub assembly's full informational
version in `toolVersion`, including commit metadata when available. This is
provenance, not a deployment compatibility condition. Direct packager callers
can supply their application assembly to `LakonaProjectPackager`; the parameterless
constructor retains its legacy shared-component version behavior. The initial
Hotfix manifest and stable manifest must have the same BuildTag.

`current.txt` names an existing version directory, and `READY` is written only
after validation completes. Full-package validation verifies the entry
assembly, manifests, checksums, active Hotfix version, BuildTag agreement,
and the packaged Hotfix configuration.

`server pack` changes `Lakona:Hotfix:DebugWatcher` from `On` to `Off` in
the staged copy of `appsettings.json`. The source project and the original
publish output keep their development settings. Omitting the setting uses the
runtime default `Off`. An environment file that enables the watcher, ambiguous
keys, or invalid switch values prevent packaging. Remove the conflicting value
or use `Off`. If an environment variable or command-line argument enables the
watcher after deployment, the host detects `lakona-server.json` and fails before
loading a loose DLL. Use the development build for file watching.

## Hotfix Installation and Activation

Packaging happens in a developer or CI workspace. Installation and activation
are node-local operations after normal deployment automation copies the zip to
the node:

```bash
lakona-tool hotfix install \
  Server.Hotfix-Release1-20260730-153045Z.zip \
  --root /srv/agar/current/hotfix

lakona-tool hotfix activate 20260730-153045Z \
  --server http://127.0.0.1:20080

lakona-tool hotfix status \
  --server http://127.0.0.1:20080

lakona-tool hotfix rollback \
  --server http://127.0.0.1:20080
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

Activate, status, and rollback use the running node's loopback-only HTTP admin
endpoint. V1 deliberately has no remote upload, public management endpoint, or
built-in cluster rollout command.

Use `hotfix activate <version> --expected-current-version <current-version>`
to activate only if the node still selects the expected current version. Omitting
the option leaves this check optional; supplying it requires a nonblank value.
The activate command validates all arguments before sending a request. Missing
values (including for `--server`), unknown or repeated options, and extra
positional arguments produce a usage error and exit code 1 without contacting
the node. An option cannot serve as another option's value.

Activation changes `previous.txt` only when selecting a different version.
After the expected-current-version check, package checksums and BuildTag checks,
an activation whose target matches both `current.txt` and the published runtime
version returns success without validation loading, republishing a generation,
or changing either pointer. Repeated activation therefore preserves the last
different version for rollback, whether or not the request repeats an OperationId.
Use the explicit reload operation when the current version must be loaded again.

If `current.txt` already selects the target but the runtime has a different
version, activation still validates and loads that target, preserving the existing
rollback pointer. Failed or canceled activation before publication restores any
pointers it changed. Cancellation while returning status after successful
publication leaves the published version and its rollback target intact; a repeat
activation confirms that version without advancing the rollback pointer.

Expected activation, rollback, and reload failures return HTTP 400 with an
`error` message and a structured `diagnostic`. Its `code`, `stage`
(`request`, `package`, `validation`, or `reload`), `candidateVersion`, `message`,
`remediation`, and `diagnostics` explain the failed attempt. `correlationId`
matches the Hotfix admin warning in server logs. Stages identify the admin
operation boundary; `reload` includes loading and publication failures.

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
that result. `loadedVersion` and `dispatchTableVersion` describe the published generation at
the time of the diagnostic, separately from the rejected candidate. They do not
assert application health. Status retains `lastOperationFailure` for the latest
expected admin failure in this process, including validation failures that do
not update the manager snapshot. A successful activate, rollback, or reload
clears it. This is not a persistent deployment history or watcher-attempt log.
Successful admin operations also return `lastOperationWarnings`, retained by
status until the next expected failure or successful operation replaces them.
These include dependency coverage warnings from validation and reload, so a
successful command does not imply that opaque factory dependencies were checked.

## Three-Node Rollout

Build the full or Hotfix artifact once and promote that immutable file through
all three nodes. Do not rebuild separately per node. Node-specific runtime
configuration and secrets are deployment inputs, not package identity.

A production rollout should:

1. verify the artifact checksum in the deployment system;
2. drain one node from new traffic;
3. install the same package on that node;
4. start the full package or activate the Hotfix through loopback;
5. wait for readiness and application smoke checks;
6. return the node to traffic;
7. repeat for the remaining nodes;
8. stop and roll back before continuing when validation fails.

Keep at least the previous stable directory and Hotfix version until the
rollout is accepted. For full deployments, use versioned release directories
and an atomically switched `current` link. For Hotfix rollback, use the
node-local rollback command.

## Runtime Configuration

Set up metrics, traces, logs, dashboards, and alerting using the
[cluster monitoring guide](./observability.md#opentelemetry-setup). Each game
process exports through the standard OpenTelemetry SDK to the monitoring tier.

The same artifact runs on every node. Select node-specific configuration with
`DOTNET_ENVIRONMENT`, for example:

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
Debian service supervisor; Hotfix activation does not require restarting the
service, while stable-host replacement can switch the release directory and
restart the unit. If another supervisor is chosen, it must provide equivalent
restart policy, logging, shutdown, and boot behavior.

PostgreSQL, MySQL, and Redis are external infrastructure whether they store
application data or Lakona Membership. Their topology, backup, persistence,
security, and lifecycle remain outside Lakona package artifacts. A three-node
Lakona deployment may select any matching Membership Adapter or use separate
stores for Membership and business data, but those services must be operated
and validated independently.
