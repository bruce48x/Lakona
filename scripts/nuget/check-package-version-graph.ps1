param(
    [string] $Base,
    [string] $Head = "HEAD"
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$options = @{ RepositoryRoot = $root; Scope = 'packages' }
$explicit = $PSBoundParameters.ContainsKey('Base') -or $PSBoundParameters.ContainsKey('Head')
if (-not $explicit -and ($env:LAKONA_VERSION_GUARD_BASE -or $env:LAKONA_VERSION_GUARD_HEAD)) {
    $Base = $env:LAKONA_VERSION_GUARD_BASE
    $Head = $env:LAKONA_VERSION_GUARD_HEAD
    $explicit = $true
}
if ($explicit) {
    if (-not $Base -or -not $Head) {
        [Console]::Error.WriteLine('An explicit range requires both base and head.')
        exit 3
    }
    $options.Mode = 'commits'
    $options.Base = $Base
    $options.Head = $Head
}
& (Join-Path $root 'scripts/git/version-guard.ps1') @options
exit $LASTEXITCODE
