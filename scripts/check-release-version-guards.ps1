param(
    [string] $RepositoryRoot
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
}

# Pathspecs keep both sides of a move and avoid line-based quoting of Git paths.
$inputs = @(
    'src/', 'skills/', 'scripts/hub/', '.github/workflows/publish-hub.yml',
    '.github/workflows/publish-nuget.yml', 'Directory.Build.props', 'Directory.Build.targets',
    'global.json', ':(icase,glob)build/**/*.props', ':(icase,glob)build/**/*.targets'
)
$PSNativeCommandUseErrorActionPreference = $false
& git --no-optional-locks -C $RepositoryRoot diff --cached --no-ext-diff --no-renames --quiet `
    --ita-invisible-in-index --ignore-submodules=none -- @inputs
if ($LASTEXITCODE -eq 0) {
    Write-Host "Skipping release version guards: no release-relevant staged changes."
    exit 0
}
if ($LASTEXITCODE -ne 1) { exit 3 }

Write-Host "Checking release version guards before commit..."
& (Join-Path $RepositoryRoot 'scripts/git/version-guard.ps1') -RepositoryRoot $RepositoryRoot -Mode staged
exit $LASTEXITCODE
