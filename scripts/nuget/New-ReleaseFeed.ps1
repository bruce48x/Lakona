[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Revision,
    [string] $Previous,
    [Parameter(Mandatory)] [string] $FeedDir
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCandidates.ps1')
. (Join-Path $PSScriptRoot 'ReleaseChannel.ps1')
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$work = Join-Path $root 'artifacts/release-candidates'
$candidates = Join-Path $work 'feed'
$feed = [IO.Path]::GetFullPath($FeedDir)
$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -or $head -cne $Revision) { throw "Expected the release checkout at $Revision." }

& (Join-Path $root 'scripts/git/version-guard.ps1') -Prepare
if ($LASTEXITCODE) { throw 'Cannot prepare the version guard.' }
$null = New-LakonaCandidateFeed $root $work $candidates $Revision
$endpoint = Get-LakonaContentEndpoint 'https://api.nuget.org/v3/index.json'
$release = New-LakonaReleaseFeed $root $candidates $feed $endpoint $Revision $Previous (Join-Path $work 'downloaded')
Write-Host "Prepared $($release.packages.Count) packages for testing."
$hash = (Get-FileHash -LiteralPath (Join-Path $feed 'candidates.json') -Algorithm SHA256).Hash
if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "manifest=$hash" -Encoding utf8 }
Write-Host "Release manifest SHA256 $hash"
