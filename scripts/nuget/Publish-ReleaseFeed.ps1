[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Revision,
    [Parameter(Mandatory)] [string] $FeedDir,
    [Parameter(Mandatory)] [string] $ManifestHash,
    [switch] $VerifyOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCandidates.ps1')
. (Join-Path $PSScriptRoot 'ReleaseChannel.ps1')
$feed = (Resolve-Path -LiteralPath $FeedDir).Path
$manifest = Get-VerifiedRelease $feed $Revision $ManifestHash
if ($VerifyOnly) { return }
if (!$env:NUGET_API_KEY) { throw 'NuGet login is required.' }

$source = 'https://api.nuget.org/v3/index.json'
$endpoint = Get-LakonaContentEndpoint $source
foreach ($package in $manifest.packages) {
    if (!$package.publish) { continue }
    $file = Join-Path $feed $package.file
    dotnet nuget push $file --api-key $env:NUGET_API_KEY --source $source --skip-duplicate
    if ($LASTEXITCODE) { throw "Failed to push $($package.file)." }
}
# Duplicate skipping handles concurrent submissions. Only a content match
# on the package endpoint completes the release.
$confirm = Join-Path (Split-Path $feed) ('confirmed-' + [IO.Path]::GetRandomFileName())
Confirm-LakonaPublication $manifest $feed $confirm $endpoint
