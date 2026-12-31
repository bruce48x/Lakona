# NuGet Publishing

NuGet publishing is performed by GitHub Actions, not local manual pushes. Each
package version is declared by the `<Version>` property in its `.csproj`.

The main Linux workflow at `.github/workflows/publish-nuget.yml` owns the
release sequence. It builds and tests the repository once, packs and publishes
NuGet packages, and only then calls the reusable Lakona Hub publishing workflow
when Hub release inputs changed.
Lakona Hub must not regain an independent `push` trigger: a failed or skipped
NuGet publication must prevent the Hub release for that commit.

Automatic release selection compares the exact commits before and after the
push, including both paths of a move. A zero base is valid only for a proven
root commit in a complete checkout. An unknown range stops the job. Fetch the
missing commits and retry, or review the complete changes before dispatching
the intended release from `main`. A merge's first parent can omit earlier
commits in the push.

Any shippable library change under `src/**` that must reach NuGet must bump the
affected package version before pushing. The release job uses
[NuGet's package content endpoint](https://learn.microsoft.com/en-us/nuget/api/package-base-address-resource)
to read the registered archives before testing and after publication.

### Upgrade and retry policy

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

### What gets published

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

### Before committing

- Bump `<Version>` in every modified release package project, including small
  bug fixes.
- Do not bump for docs-only or test-only changes unless packed content changes.
- When a bumped library is consumed by generated scaffolding, update matching
  release-version data, template constants, sample references, and changelog
  milestones in the same change.
- Run the package dependency closure guard:

```powershell
pwsh -NoProfile -File scripts/nuget/check-package-version-graph.ps1
```

Install the repository Git hooks once per clone so this same guard runs before
any commit whose staged files can affect package outputs:

```powershell
pwsh -NoProfile -File scripts/git/install-hooks.ps1
```

Hook installation prepares the local [version guard](../tool/package-version-graph.md#execution-model).
To refresh it without changing Git configuration, run
`pwsh -NoProfile -File scripts/git/version-guard.ps1 -Prepare`.
Both wrappers require this prepared build and a complete result for each
requested check.

For local pack verification only:

```powershell
New-Item -ItemType Directory -Force artifacts/nuget | Out-Null
Get-ChildItem src -Filter *.csproj -Recurse | ForEach-Object {
  dotnet pack $_.FullName --no-restore -c Release -o artifacts/nuget
}
```
