# Package Version Graph Guard

A published NuGet `PackageId` and `Version` pair is immutable. If a
consumer still names an old dependency, rerunning publication with
`--skip-duplicate` leaves that metadata in place. The consumer needs a
new version too.

Lakona checks this locally in two steps. The **package graph** follows
packed inputs to their direct and transitive consumers. The **ProjectSystem
consumer check** covers the files and versions embedded in the generator
that ships with Tool and Hub. ProjectSystem itself has no package version.

For the commands to run before a commit, see [NuGet Publishing](../contributing/nuget-publishing.md).
For a failure, start with the [examples](#expected-behavior) and follow
the dependency path in the diagnostic.

## Reading Map

| Question | Start here |
| --- | --- |
| Why must downstream package versions change? | [Problem Model](#problem-model) |
| Which repository relationships become graph edges? | [Graph Construction](#graph-construction) |
| Which Git trees are compared? | [Change Detection](#change-detection) |
| How are required bumps propagated? | [Required Bump Algorithm](#required-bump-algorithm) |
| Where does the guard run? | [Execution Model](#execution-model) |

The guard works from local Git and project data. It cannot detect or
repair bad packages already on nuget.org, select semantic version
numbers, infer external compatibility from NuGet ranges, or replace
API and runtime tests. Release checks place no coordinated upgrade
requirement on downstream applications.

## Problem Model

`dotnet pack` converts most `ProjectReference` edges between packable projects
into package dependencies in the generated `.nuspec`.

One implementation change can require several new immutable artifacts.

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
package declares each such project with `PackageInputProject`. A source change
under that project requires a new owner package version even though there is no
NuGet dependency edge. `Lakona.Game.Server.Hotfix.Generators` uses this path
because its compiler extension ships inside `Lakona.Game.Server`.
`Lakona.Rpc.Analyzers` uses the same path because its compiler extension ships
inside `Lakona.Rpc.Core`. Hotfix authoring types are compiled directly into
`Lakona.Game.Server` and therefore do not form a separate artifact edge.

## Definitions

| Term | Meaning |
| --- | --- |
| Package node | A packable project with a package ID and version. |
| Artifact dependency edge | A consumer's dependency on a package that can appear in its generated metadata. |
| Version-source edge | A consumer embeds another package's version in generated code, templates, or other packed content. |
| Bundled project input | A non-packable project identified by an owner's `PackageInputProject`. |
| ProjectSystem consumer input | A file used to build or populate the generator shipped by Tool and Hub. |
| Changed package artifact | A package whose packed inputs or version changed across the comparison. |
| Required bump | A package that needs a new `<Version>` because its own artifact or a dependency changed. |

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

Scan `src/**/*.csproj`. A node needs nonempty `PackageId` and `Version`
values. Exclude projects with `IsPackable=false`. Projects with
`PackAsTool=true` follow the same rule.

### Artifact Dependency Edges

For a `ProjectReference` between two package nodes, suppress the edge
only when both `ReferenceOutputAssembly="false"` and `PrivateAssets="all"`
are present. Either attribute alone retains the edge. This conservative
rule applies to every package chain in `src/**`. Model structural
exceptions with explicit metadata and keep package names out of the rule.

### Bundled Project Inputs

Each `PackageInputProject` makes the referenced project file and its
directory tree packed inputs of the owner. The internal project stays
outside the graph and the generated `.nuspec`.

### Version-Source Edges and ProjectSystem Consumer Inputs

Some package metadata changes are not `ProjectReference` edges. For package
nodes, the graph discovers these edges by parsing `XmlPeek` tasks whose `Query`
is `/Project/PropertyGroup/Version/text()` and whose `XmlInputPath` resolves to
another package node.

`Lakona.ProjectSystem` uses the same pattern to write
`GeneratedProjectPackageVersions.g.cs`. A separate check compares the
changed paths with the [ProjectSystem inputs](../../scripts/Lakona.VersionGuard/ProjectSystemConsumers/ProjectSystemReleaseInputs.cs)
shared by Tool and Hub. A match requires new versions of both consumers.

- Files under `src/Lakona.ProjectSystem/` except Markdown
- The complete public [Skill Pack](agent-skills.md) under `skills/**`
- Repository-level .NET build inputs
- Project files read by ProjectSystem's version-query `XmlPeek` tasks.
  A change to the referenced project file counts even if the version
  text itself stays the same.

Both rules use the XML structure. Avoid package-name allowlists and
general MSBuild property dataflow analysis.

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

### Development Comparison

In development, each package and Hub have their own **version boundary**.
The [history reader](../../scripts/Lakona.VersionGuard/PackageVersions/ProjectVersionHistory.cs)
follows the first-parent history of `HEAD` to find the commit that
introduced the project's current committed version. Editing the project
without changing `<Version>` leaves the boundary intact. A new project's
history begins with its first commit. At a merge, the comparison uses the
result seen on the target branch. Local checks need neither release tags
nor access to NuGet.

The default candidate is `HEAD` in a clean checkout and the working tree
when tracked or untracked files change. A staged check uses the pinned
`HEAD` as its base. An [explicit comparison](#local-base-resolution)
also uses one base for all projects.

```mermaid
flowchart TD
    C["Select candidate"] --> F{"Explicit range or staged check?"}
    F -- Yes --> S["Use the same base for every project"]
    F -- No --> A["Find each project's last version change"]
    A --> G["Group projects by version commit"]
    S --> E["Evaluate the full graph in each range"]
    G --> E
    E --> V["Report each target only in its own range"]
```

For example, suppose an independent package ships as `1.0.1`. A later edit
to its packed README requires a new version. An unrelated Tool version
change cannot hide the edit. Moving the package to `1.0.2` covers that
README change. Retrying the same tree requires no further bump. The staged
check still requires the changed inputs and the version bump together.

For the [upgrade policy](../contributing/nuget-publishing.md#upgrade-and-retry-policy),
a local version edit must advance from the committed version. If the
version in the candidate matches `HEAD`, the development check also
verifies that the most recent committed bump went forward.

### Packed Inputs

A package can change through its project directory, a linked file, a
bundled project, or shared build configuration. Check the candidate
project's `Compile Include`, `None Include`, `Content Include`, and
`EmbeddedResource Include` paths and the directories named by
`PackageInputProject`. The reader resolves paths structurally. It does
not run MSBuild to expand arbitrary item expressions.

Repository-wide inputs include `Directory.Build.props`,
`Directory.Build.targets`, `global.json`, and `.props` or `.targets`
under `build/`. Keep `bin/**`, `obj/**`, editor caches, and generated
output ignored. Tests and docs outside a package directory only affect
that package when declared as inputs. Changes anywhere under the
package directory count conservatively.

## Required Bump Algorithm

Build the graph from the candidate projects. The guard compares version
values by project path and treats a new package as having a new version.
In development, committed version values come from `HEAD`. The changed
input paths for each target go back to its own version boundary. For
staged and explicit comparisons, both come from the selected range.

1. Mark a package `versionChanged` if its version differs from the base.
   A package with a version change or a direct packed-input change has
   `artifactChanged` and enters the required set.
2. Start the work queue with packages whose **direct inputs** changed.
   An edit to `<Version>` in the package's own project file normally
   qualifies because that file is in the package directory.
3. Walk the reverse edges to all consumers. For `C -> A -> B`, a change
   to `B` requires a new `A` and a new `C` so the published dependency
   chain points to the updated artifacts.
4. Evaluate the full graph for each range, then report missing bumps
   only for targets in that range. A dependency that already advanced
   can still require a new version of a consumer released earlier.
5. Check Tool and Hub against the shared ProjectSystem inputs over each
   consumer's own range. Hub also has
   [application-specific release inputs](lakona-hub.md#version-and-publication).

```mermaid
flowchart TD
    D["Changed paths and candidate projects"] --> P["Find changed package artifacts"]
    P --> R["Require a new version for each"]
    R --> Q["Schedule packages with changed direct inputs"]
    Q --> W["Follow reverse edges and schedule each consumer once"]
    W --> M["Find required packages with unchanged versions"]
    D --> S["Check shared ProjectSystem inputs for Tool and Hub"]
    D --> H["Check Hub application inputs"]
    M --> F["Report each target in its own range"]
    S --> F
    H --> F
```

The required set records each package's first reason. A separate set tracks
packages already scheduled in this comparison. The breadth-first walk follows
project references and version sources, so shared consumers enter the queue
once even when several roots reach them. A version change outside the current
range cannot start propagation by itself. A package that already bumped still
passes on changes from dependencies in the current range.

A reachable cycle terminates under the same rule. A missing bump on a cycle
includes the return path in its diagnostic. A cycle alone adds no bump or
separate guard failure.

Adding, modifying, moving or deleting a public skill under `skills/`
requires new versions of both Tool and Hub. Repository-only
skills in `.agents/skills/` do not ship. Packages outside the consumer
graph can advance independently.

The package diagnostic names the package, its current version, the
reason, and the base commit. A transitive failure shows a path back to
the changed dependency. Tool and Hub input failures list the relevant
changed paths.

```txt
Lakona.Game.Server <current>: Lakona.Game.Server changed its packed inputs. (base <commit>)
```

## Expected Behavior

| Change | Required version changes |
| --- | --- |
| `Lakona.Rpc.Core` source | Bump Core and all direct and transitive package consumers. |
| `Lakona.Game.Server.Hotfix.Generators` | Its `PackageInputProject` owner is `Lakona.Game.Server`. Hotfix authoring types compiled directly into that server package also count as its own inputs. |
| `Lakona.Rpc.Analyzers` | Its owner `Lakona.Rpc.Core` changes. Follow the graph through RPC consumers and `Lakona.Game.Server`. |
| A runtime version embedded in generated projects | The changed runtime project file requires new `Lakona.Tool` and Hub versions. ProjectSystem stays versionless. |
| Public Skill or ProjectSystem build input | Bump Tool and Hub even when neither adapter implementation changed. |
| Isolated `src/Lakona.Tool` implementation | Only Tool needs a bump if no other dependency or packed input changed. |

For the bundled generator and analyzer cases, follow each owner through
the package graph. When the resulting version edits touch projects read
by ProjectSystem, the shared input check also requires Tool and Hub.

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

Configure the tracked hooks once per clone.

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

Keep the prepared check fast enough for every development pass.

- It must not restore, build, pack, or query NuGet.
- It reads project files and local Git metadata using `git ls-files`,
  `git log`, `git ls-tree`, `git diff`, `git diff-tree`, and `git cat-file`.
- Projects sharing a version commit share a change list and graph check.
  Staged checks skip the history walk entirely.
- For the current repository size, the target runtime is under one second after
  the guard is loaded.

A failure must give maintainers enough evidence to act.

- It must report all missing version bumps in one failure.
- It must show the dependency path that forced each bump.
- It must fail when the comparison base cannot be resolved.
- It must use explicit suppressions for known structural exceptions.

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
overrides, development checks use the
[per-project version boundaries](#development-comparison).

## CI Enforcement

`.github/workflows/publish-nuget.yml` checks out full history, restores and
builds the repository, then runs every test project. The repository-guard test
project therefore validates the package graph before the workflow reaches
`dotnet pack`. A missing required bump fails the test job and prevents stale
dependency metadata from being packed or published.

CI checks out full history to resolve each version boundary. Missing or
shallow history fails automatic selection. Maintainers can supply two
known revisions for an explicit diagnostic comparison.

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
