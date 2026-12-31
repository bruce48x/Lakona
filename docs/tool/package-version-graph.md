# Package Version Graph Guard

## Purpose

Lakona packages are published from a monorepo, but NuGet packages are immutable
once a `PackageId` + `Version` pair exists. If a package dependency changes and
the consuming package keeps the same version, a later publish with
`--skip-duplicate` cannot repair the already-published consumer package. Users
then restore stale dependency metadata even though the source tree looks
correct.

This document defines a local, graph-based version guard. It detects when a
package or generated-template dependency edge changed and requires every
affected published package to receive a new version. It intentionally does not
query nuget.org or compare against already-published remote packages.

The diagrams explain graph direction and propagation. The definitions,
algorithms, and maintenance rules following them remain the precise contract.

## Reading Map

| Question | Start here |
| --- | --- |
| Why must downstream package versions change? | [Problem Model](#problem-model) |
| Which repository relationships become graph edges? | [Graph Construction](#graph-construction) |
| Which Git trees are compared? | [Change Detection](#change-detection) |
| How are required bumps propagated? | [Required Bump Algorithm](#required-bump-algorithm) |
| Where does the guard run? | [Execution Model](#execution-model) |

## Non-Goals

- Detecting or repairing already-published bad packages.
- Deciding semantic version numbers or major/minor/patch policy.
- Replacing focused API or runtime compatibility tests.
- Requiring every downstream application to upgrade all packages together.
- Inferring external package compatibility from NuGet ranges.

## Problem Model

`dotnet pack` converts most `ProjectReference` edges between packable projects
into package dependencies in the generated `.nuspec`.

For example, one runtime-package change can require several new immutable
artifacts even though only the first package's implementation changed:

```mermaid
flowchart LR
    R["Lakona.Rpc.Server<br/>packed artifact changes"] -->|"its own version must change"| RV["New Rpc.Server version"]
    RV -->|"Game.Server nuspec embeds dependency version"| G["New Lakona.Game.Server version"]
    G -->|"ProjectSystem embeds runtime version<br/>into generated projects"| P["Lakona.ProjectSystem<br/>versionless internal input"]
    P --> T["New Lakona.Tool version"]
    P --> H["New Lakona Hub version"]

    N["Already-published package metadata<br/>cannot be repaired in place"] -.-> RV
```

If `Lakona.Rpc.Server` changes from version `X` to `Y`, then
`Lakona.Game.Server` must publish a new version so its `.nuspec` depends on
`Y`. Because the internal `Lakona.ProjectSystem` module embeds that Game Server
version into generated projects, its published consumers `Lakona.Tool` and
Lakona Hub must also receive new versions. `Lakona.ProjectSystem` itself has no
package identity or independently published version.

Some package assets come from internal, non-packable projects. Their owning
package declares each such project with `PackageInputProject`; a source change
under that project requires a new owner package version even though there is no
NuGet dependency edge. `Lakona.Game.Server.Hotfix.Generators` uses this path
because its compiler extension ships inside `Lakona.Game.Server`.
`Lakona.Rpc.Analyzers` uses the same path because its compiler extension ships
inside `Lakona.Rpc.Core`. Hotfix authoring types are compiled directly into
`Lakona.Game.Server` and therefore do not form a separate artifact edge.

The required behavior is not specific to Hotfix packages. It applies to every
packable package dependency chain in `src/**`.

## Definitions

- **Package node**: a `src/**.csproj` with a `PackageId` and a package version,
  unless explicitly marked non-packable with `IsPackable=false`.
- **Artifact dependency edge**: a dependency from package node `A` to package
  node `B` that can appear in `A`'s generated package metadata.
- **Version-source edge**: a dependency from package node `A` to package node
  `B` where `A` embeds `B`'s package version into generated code, templates, or
  other packed content.
- **ProjectSystem consumer input**: source owned by the internal ProjectSystem
  module, or a package project whose version it embeds; changes require new
  Tool and Hub versions without turning ProjectSystem into a package node.
- **Bundled project input**: a non-packable project named by a package node's
  `PackageInputProject` item whose output is embedded in the owner's package.
- **Changed package artifact**: a package node whose packed source/content or
  package version changed between the selected Git base and head.
- **Required bump**: a package node that must change its `<Version>` because
  its own packed artifact changed or because an upstream dependency node
  changed.

## Graph Construction

The guard builds directed edges from each consumer toward the input whose
artifact or version it consumes. Required bumps later walk those edges in
reverse, from a changed input to every affected consumer.

```mermaid
flowchart LR
    CP["Consumer package"] -->|"artifact dependency<br/>packaging ProjectReference"| DP["Dependency package"]
    VP["Package embedding a version"] -->|"version-source edge<br/>structural XmlPeek"| VD["Referenced package version"]
    OP["Owning package"] -->|"PackageInputProject<br/>bundled packed input"| NP["Non-packable internal project"]

    T["Lakona.Tool"] -->|"ProjectSystem consumer input"| PS["Lakona.ProjectSystem<br/>non-packable and versionless"]
    H["Lakona Hub"] -->|"ProjectSystem consumer input"| PS
    PS -->|"generated version constants"| RP["Runtime package projects"]

    D["Graph direction"] -.->|"consumer → dependency or input"| CP
```

### Package Nodes

Scan `src/**/*.csproj`. A project is a package node when all are true:

- It has `PackageId`.
- It has `Version`.
- `IsPackable` is not `false`.

`PackAsTool=true` projects are normal package nodes.

### Artifact Dependency Edges

For each package node, parse `ProjectReference` items. If the referenced project
is also a package node, add an artifact dependency edge unless the reference is
explicitly configured as a non-package implementation detail.

Suppression rule:

- Ignore a `ProjectReference` only when it has both
  `ReferenceOutputAssembly="false"` and `PrivateAssets="all"`.

This rule is intentionally conservative. If a non-packaging reference does not
match it, add an explicit metadata marker instead of special-casing package
names.

### Bundled Project Inputs

For each `PackageInputProject`, treat the referenced project file and every
source file under its directory as packed inputs of the declaring package.
This is an ownership marker, not a NuGet dependency edge, so the internal
project does not become a package node or appear in a generated `.nuspec`.

### Version-Source Edges and ProjectSystem Consumer Inputs

Some package metadata changes are not `ProjectReference` edges. For package
nodes, the graph discovers these edges by parsing `XmlPeek` tasks whose `Query`
is `/Project/PropertyGroup/Version/text()` and whose `XmlInputPath` resolves to
another package node.

`Lakona.ProjectSystem` uses the same structural `XmlPeek` pattern to write
`GeneratedProjectPackageVersions.g.cs`, but it is an internal non-packable
module rather than a package node. The separate ProjectSystem consumer guard
treats its source tree and every referenced runtime package project as release
inputs of both `Lakona.Tool` and Lakona Hub.

Both rules are intentionally structural; neither uses a package-name allowlist.
Do not attempt general MSBuild property dataflow analysis.

## Change Detection

The commit hook first asks Git whether any staged paths can affect a
release. The full check pins `HEAD` and applies one raw cached diff from
Git's selected index to that commit. The NuGet and Hub guards share the
resulting snapshot and look up project XML by the captured object IDs.
This preserves partial staging and alternate indices.

Both the prefilter and the full check exclude `git add -N` placeholders.
Git's index listing can give a placeholder and a staged empty file the
same object ID. The cached diff includes the empty file only once it is
actually staged. Paths are NUL-delimited in the raw diff. A move contributes
both deletion and addition. Unmerged entries, unreadable objects and
missing required projects fail the check.
Working tree files cannot supply a missing staged version or change a
ProjectSystem dependency in this mode.

A comparison of two explicit commits reads paths, versions and ProjectSystem
inputs from those commits. Development checks can also include tracked
and untracked, non-ignored working tree inputs.

Development base/head resolution:

- If explicit `LAKONA_VERSION_GUARD_BASE` and `LAKONA_VERSION_GUARD_HEAD`
  overrides are present, use them.
- Otherwise find the most recent commit where
  `src/Lakona.Tool/Lakona.Tool.csproj` changed its `<Version>` value.
- If package-relevant changes exist after that latest Tool version anchor, use
  the latest Tool version anchor commit as `base`.
- If no package-relevant changes exist after the latest Tool version anchor,
  use the previous Tool version anchor commit as `base`, falling back to the
  latest anchor's first parent when there is no previous anchor.
- Use `HEAD` as `head` for a clean working tree.
- Use the working tree as `head` when tracked or untracked local changes are
  present.

```mermaid
flowchart TD
    S["Resolve comparison range"] --> O{"Both explicit base and<br/>head overrides present?"}
    O -- "Yes" --> OV["base and head = explicit overrides"]
    O -- "No" --> A{"Reliable latest Tool<br/>version anchor found?"}
    A -- "No" --> F["Fail with actionable base-override guidance"]
    A -- "Yes" --> C{"Package-relevant changes exist<br/>after latest Tool anchor?"}
    C -- "Yes" --> BL["base = latest Tool anchor"]
    C -- "No" --> BP["base = previous Tool anchor<br/>or latest anchor first parent"]

    BL --> H
    BP --> H
    H -- "Yes" --> WT["head = working tree"]
    H -- "No" --> GH["head = HEAD"]
```

This keeps package-only changes after a completed Tool release anchored after
that committed Tool version anchor, so a missing new Tool bump is still
reported. When
the latest Tool bump is the current release boundary, the guard falls back to
the previous Tool anchor so the current Tool bump and the package changes that
caused it stay in the same comparison range.

For each package node:

1. Read current and base `<Version>`.
2. Detect whether any file that can affect the packed artifact changed.
3. Mark `versionChanged` when the `<Version>` value differs.
4. Mark `artifactChanged` when packed inputs changed or `versionChanged` is
   true.

Packed input detection is conservative:

- Include files under the package project directory.
- Include files linked into the project with `Compile Include`, `None Include`,
  `EmbeddedResource Include`, or equivalent packable item metadata.
- Include project directories declared through `PackageInputProject`.
- Include repository-level build inputs that can affect all package outputs:
  `Directory.Build.props`, `Directory.Build.targets`, `global.json`, and shared
  imported `.props` or `.targets` files under repository-owned build paths.
- Exclude `bin/**`, `obj/**`, editor caches, and generated build outputs.
- Exclude test projects and docs outside the package directory unless the
  package explicitly packs them.

## Required Bump Algorithm

The algorithm computes required version bumps from changed package artifacts and
the reverse dependency graph.

```mermaid
flowchart TD
    C["Find every package where<br/>artifactChanged = true"] --> I["Add each changed package to<br/>required set and work queue"]
    I --> W{"Work queue empty?"}
    W -- "No" --> P["Pop one changed or affected package"]
    P --> R["Enumerate reverse-edge consumers"]
    R --> M{"Another consumer?"}
    M -- "No" --> W
    M -- "Yes" --> U{"Consumer already required?"}
    U -- "No" --> A["Add consumer to required set<br/>and work queue"]
    U -- "Yes" --> M
    A --> M
    W -- "Yes" --> T{"Any required package other<br/>than Lakona.Tool?"}
    T -- "Yes" --> TA["Require Lakona.Tool release anchor"]
    T -- "No" --> V["Compare required set with versionChanged"]
    TA --> V
    V --> F["Report every required package<br/>whose version did not change"]
```

The transitive walk is required. If `B` changes, `A -> B` must bump. Once `A`
bumps, `C -> A` must also bump so `C`'s `.nuspec` points at the new `A`
version.

`Lakona.Tool` is the repository release anchor. If any package in the required
set other than `Lakona.Tool` changes, `Lakona.Tool` must also change version.
This keeps generated project package constants aligned with each repository
release and gives the guard a stable local comparison anchor for the next run.

The guard reports all failures in one run. A failure message shows:

- the package that must bump,
- the changed dependency path that forced the bump,
- the current version,
- the file or dependency edge that changed.

Example shape:

```txt
Lakona.Game.Server must bump because:
  Lakona.Game.Server changed its packed inputs.
Current Lakona.Game.Server version is unchanged at <current>.
```

## Expected Behavior

### Runtime Package Change

If `Lakona.Rpc.Core` source changes and its version changes, every packable
package that directly or transitively depends on `Lakona.Rpc.Core` through
artifact dependency edges must also change version.

### Bundled Hotfix Asset Change

If the internal Hotfix abstractions or generator project changes, its
`PackageInputProject` owner must publish a new version:

```txt
Lakona.Game.Server
```

The ProjectSystem consumer guard then observes the generated
`Lakona.Game.Server` version input and requires new `Lakona.Tool` and Lakona Hub
versions, without assigning ProjectSystem a package version.

### Bundled RPC Analyzer Change

If the internal `Lakona.Rpc.Analyzers` project changes, its
`PackageInputProject` owner `Lakona.Rpc.Core` must publish a new version. The
normal package graph carries that change through every RPC runtime consumer and
`Lakona.Game.Server`; the ProjectSystem consumer guard carries the generated
version change into Tool and Hub without an analyzer-specific rule.

### Tool Template Version Change

If a runtime package version changes and `Lakona.ProjectSystem` embeds that
version into generated starter projects, `Lakona.Tool` and Lakona Hub must
change version even if neither adapter implementation changed. ProjectSystem
remains versionless and non-packable.

### Isolated Tool Code Change

If only `src/Lakona.Tool` implementation changes, only `Lakona.Tool` is
required to bump unless other graph edges or packed inputs changed.

## Execution Model

The non-packable console project under `scripts/Lakona.VersionGuard/` owns
the NuGet graph, Hub policy, shared ProjectSystem inputs and Git comparisons.
It has no runtime package or test framework dependencies. Repository tests
reference the same project. Fixture creation and Git writes stay in the
test project, which allocates its own temporary directories and isolates
the environment of both direct and nested Git processes.

```mermaid
flowchart LR
    Hook["pre-commit"] --> Local["Prepared .NET console tool"]
    Manual["Manual package graph check"] --> Local
    Local --> Policy["ReleaseVersionGuard"]
    Repo["Repository tests"] --> Policy
    Tests["Fixture tests"] --> Policy
    Policy --> Result["Per-scope results and required version changes"]
```

### Local Commit Enforcement

Each clone should configure the tracked hooks with:

```powershell
pwsh -NoProfile -File scripts/git/install-hooks.ps1
```

Installation prepares the tool in `artifacts/version-guard` before
configuring Git. Rebuild it after changes to guard sources, build inputs
or the prepared output.

```powershell
pwsh -NoProfile -File scripts/git/version-guard.ps1 -Prepare
```

Each preparation builds in a private staging directory. The executable
must report the build ID embedded during this preparation, the expected
protocol and both supported scopes. After rechecking the inputs and
outputs, the script moves the verified directory to `versions/<build-id>`
and atomically replaces `current.json`. A concurrent preparation fails
with a lock diagnostic. Retry after the first writer exits.

Each check reads the pointer once and runs that immutable version.
A failed preparation preserves the previous pointer. If its inputs are
stale, checks stay blocked until preparation succeeds. After upgrading
from the old `prepared.json` layout, run `-Prepare` once. No old executable
is adopted. Old versions and interrupted staging directories are safe to
remove when no check or preparation is running. Keep the current version
or prepare again after cleaning `artifacts/version-guard`.

The pre-commit entry point is `scripts/check-release-version-guards.ps1`.
The manual package entry point is `scripts/nuget/check-package-version-graph.ps1`.
They validate source and output fingerprints and require a complete result
for each requested scope. A missing or stale tool blocks the check even
when another test build exists. The wrappers return 0 for success or a
documented skip, 1 for missing bumps, 2 for a tool failure and 3 when
the comparison inputs cannot be determined.

The guard must be fast enough to run on every development finish pass:

- It must not restore, build, pack, or query NuGet.
- It reads only project files, relevant repository metadata, and `git
  ls-files`, `git ls-tree` and `git cat-file` output.
- Its expected cost is proportional to package projects plus dependency edges
  plus the Git file lists and changed paths.
- For the current repository size, the target runtime is under one second after
  the guard is loaded.

The guard must be precise enough that maintainers do not learn to ignore it:

- It must report all missing version bumps in one failure.
- It must show the dependency path that forced each bump.
- It must fail when the comparison base cannot be resolved instead of
  silently skipping.
- It must use explicit suppressions for known structural exceptions rather
  than package-name special cases.

## Local Base Resolution

Use `scripts/check-release-version-guards.ps1` to check what a commit would
include. With no release-related staged paths this entry point skips the
checks. The hook ignores diagnostic range overrides.

Use `scripts/git/version-guard.ps1 -Mode worktree` to inspect both scopes
during development. The manual NuGet wrapper also accepts
`-Base <revision> -Head <revision>`. When only `-Base` is supplied, the
head defaults to `HEAD`. A literal `WORKTREE` includes local files.

Staged, worktree and development checks apply the
[upgrade policy](../contributing/nuget-publishing.md#upgrade-and-retry-policy)
after determining required bumps. The prepared tool uses the .NET SDK's
`NuGet.Versioning` comparer. An explicit comparison of two historical
commits checks the dependency graph in the requested direction and can run
backwards. Automatic publication checks version order independently.

The repository tests and manual NuGet wrapper support paired
`LAKONA_VERSION_GUARD_BASE` and `LAKONA_VERSION_GUARD_HEAD` overrides.
The Hub repository test uses `LAKONA_HUB_VERSION_GUARD_BASE` and
`LAKONA_HUB_VERSION_GUARD_HEAD`. An incomplete pair fails. Without
overrides, development checks use the anchor selection described in
[Change Detection](#change-detection). The Hub checks use the Hub project
and its own release inputs for that selection.

## CI Enforcement

`.github/workflows/publish-nuget.yml` checks out full history, restores and
builds the repository, then runs every test project. The repository-guard test
project therefore validates the package graph before the workflow reaches
`dotnet pack`. A missing required bump fails the test job and prevents stale
dependency metadata from being packed or published.

Full history is required so the guard can resolve the latest
`Lakona.Tool` version anchor and its predecessor. CI relies on the default
anchor. Explicit base/head overrides remain limited to maintainer diagnostics
and unusual repository-history repairs.

## Maintenance Rules

- Do not encode accident-specific package IDs or version thresholds.
- Treat new packable projects as graph nodes automatically.
- Treat new `ProjectReference` edges between package nodes as dependency edges
  automatically.
- Add explicit edge metadata only for structural exceptions.
- Keep parser and graph-algorithm tests fixture-based, including direct,
  transitive, version-source, non-packable, and suppressed-reference cases.
- Do not hard-code real published package versions into algorithm fixtures.
- Keep failure output concrete enough that a maintainer knows exactly which
  package version must change and why.
- Keep online NuGet metadata comparison separate if it is added.
