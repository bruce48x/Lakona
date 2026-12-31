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
affected package version before pushing. Publishing uses `--skip-duplicate`, so
an unchanged published version can make CI succeed while silently skipping the
changed package.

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
