# NuGet Publishing

GitHub Actions publishes Lakona packages. Declare each package's
`<Version>` in its `.csproj`. Use local packing to verify release
candidates and leave publication to CI.

## Decide Which Versions to Change

A published package ID and version identify an immutable artifact.
The release job uses
[NuGet's package content endpoint](https://learn.microsoft.com/en-us/nuget/api/package-base-address-resource)
to read the registered archives before testing and after publication.

- Bump every affected release package before pushing a shippable change
  under `src/**`, including small fixes. Follow the
  [package graph](../tool/package-version-graph.md#required-bump-algorithm)
  to find consumers whose dependency metadata also changes.
- For generated projects, check ProjectSystem's embedded version inputs.
  Update Tool and Hub versions when required, along with related release
  data, template constants, sample references, and applicable
  [changelog milestones](../changelog.md).
- Documentation and tests alone usually require no package change.
  Check packed content and declared release inputs. For example, edits
  to the public [Skill Pack](../tool/agent-skills.md) ship in Tool and Hub.

### Upgrade and Retry Policy

When a release version changes it must advance in NuGet's package order.
For example, `1.2.0-preview.2` precedes `1.2.0-preview.10`, which precedes
`1.2.0`. Adding build metadata or a trailing zero does not advance the
version. The local guard compares declared versions, and automatic releases
also compare the two ends of the push. These checks do not query nuget.org.

Retry a failed upload with the same immutable artifacts. Duplicate skipping
allows unchanged packages in the release set to be retried. It cannot make a
rebuilt package with different contents replace a published version. Give a
corrected build a higher version. Operational rollback selects an existing
known-good artifact and leaves its published identity intact.

### What Gets Published

The [release builder](../../scripts/nuget/New-ReleaseFeed.ps1) builds all
declared packages in a fresh directory. It checks each package's identity,
dependencies and files against its project and the evaluated pack inputs.
An existing package with matching metadata and assets is reused, including its
original archive and repository signature. ZIP timestamps do not affect this
comparison.

A rebuild may embed a new source revision in compiled binaries. To reuse an
earlier dependency, the release job requires an earlier source commit in the
release history, a passing package version guard over that range, an unchanged
project declaration, the same metadata except for the commit, the same paths
and identical non-binary payloads. It then tests the registered archive itself.
An unproven origin, conflicting version or changed build of the same revision
blocks release. Check the history and advance affected versions when needed.

The tested feed contains one archive per identity and a manifest tied to the
checkout. The verification job passes its SHA-256 digest separately to the
release job. The latter verifies the set and byte hashes before login and again
before pushing any new packages. A [duplicate upload](https://learn.microsoft.com/en-us/nuget/api/package-publish-resource)
can race with another publisher. Even when NuGet accepts the upload or skips a
duplicate, the job reads back every package and checks the metadata and assets.
It retries missing registrations for up to ten minutes. Conflicts and other
HTTP failures block Hub publication. A retry can use the original artifact.

## Run the Local Checks

Install the tracked Git hooks once per clone. Installation prepares the
[version guard](../tool/package-version-graph.md#execution-model).

```powershell
pwsh -NoProfile -File scripts/git/install-hooks.ps1
```

If the prepared build is missing or stale, refresh it without changing
Git configuration.

```powershell
pwsh -NoProfile -File scripts/git/version-guard.ps1 -Prepare
```

Run the package check during development. The second command checks both
NuGet and Hub inputs in the working tree.

```powershell
pwsh -NoProfile -File scripts/nuget/check-package-version-graph.ps1
pwsh -NoProfile -File scripts/git/version-guard.ps1 -Mode worktree
```

Immediately before committing, run
`pwsh -NoProfile -File scripts/check-release-version-guards.ps1`.
The hook checks the staged snapshot and skips changes outside its
release paths. All wrappers require complete results for the requested
checks. An unstaged version edit cannot satisfy a staged check.

### Verify Local Packages

For a local feed, pack the candidates from the same checkout. Start with
an empty output directory so older archives cannot affect validation.

```powershell
New-Item -ItemType Directory -Force artifacts/nuget | Out-Null
Get-ChildItem -Path src -Filter *.csproj -File -Depth 1 | ForEach-Object {
    dotnet pack $_.FullName -c Release --artifacts-path artifacts/release-packages -o artifacts/nuget
    if ($LASTEXITCODE -ne 0) { throw "Packing failed for $($_.Name)" }
}
```

To verify the distributable server and a subsequent Hotfix activation,
follow the [extracted server package check](testing.md#extracted-server-package).

## How CI Selects and Publishes a Release

The [Linux workflow](../../.github/workflows/publish-nuget.yml) runs the
repository tests. A release run verifies the selected feed, checks the Tool's
Skill Pack, boots the extracted server package, and publishes new archives.
A failed or skipped NuGet publication
must block the [Hub release](../tool/lakona-hub.md#version-and-publication).
Keep Hub as a reusable workflow without an independent `push` trigger.

Automatic release selection compares the exact commits before and after the
push, including both paths of a move. A zero base is valid only for a proven
root commit in a complete checkout. An unknown range stops the job. Fetch the
missing commits and retry, or review the complete changes before dispatching
the intended release from `main`. A merge's first parent can omit earlier
commits in the push.

For a push to `main`, [release selection](../../scripts/Lakona.VersionGuard/ReleaseScope.cs)
returns `all` for Hub or shared ProjectSystem inputs, `nuget` for other
`src/` changes, and `none` otherwise. Manual dispatch can run validation
alone. Requesting `publish_hub` also selects NuGet publication. Both
publishing options require `main`.
