#Requires -Version 7.0
<#
.SYNOPSIS
Sync and restore Unity samples from this checkout with the editors closed.
.EXAMPLE
pwsh -File scripts/unity/restore-samples.ps1 -Sample Game.Unity.Agar
.EXAMPLE
pwsh -File scripts/unity/restore-samples.ps1 -Check -PackageSource ./artifacts
#>
[CmdletBinding()]
param(
    [ValidateSet("Game.Unity.Agar", "Game.Unity.MMO", "Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.MemoryPack.Kcp")]
    [string[]]$Sample,
    [switch]$Check,
    [string]$PackageSource,
    [string]$NuGetForUnityPath,
    [string]$SamplesRoot = (Join-Path $PSScriptRoot '../../samples')
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$SamplesRoot = (Resolve-Path -LiteralPath $SamplesRoot).Path
$work = Join-Path $root '.tmp/unity-samples'
if (!$Sample) {
    $Sample = @(Get-ChildItem -LiteralPath $SamplesRoot -Filter '*.Unity.*' -Directory | ForEach-Object Name)
}
if (!$Sample) { throw "No Unity samples in $SamplesRoot." }
$versions = foreach ($name in $Sample) {
    $manifest = Get-Content -LiteralPath "$SamplesRoot/$name/Client/Packages/manifest.json" -Raw | ConvertFrom-Json
    $manifest.dependencies.'com.github-glitchenzo.nugetforunity'
}
$versions = @($versions | Sort-Object -Unique)
if ($versions.Count -ne 1 -or !$versions[0]) { throw 'Expected one NuGetForUnity version for all samples.' }
if (!$NuGetForUnityPath) {
    $tools = Join-Path $work "tools/$($versions[0])"
    $NuGetForUnityPath = Join-Path $tools $(if ($IsWindows) { 'nugetforunity.exe' } else { 'nugetforunity' })
    if (!(Test-Path -LiteralPath $NuGetForUnityPath)) {
        dotnet tool install NuGetForUnity.Cli --version $versions[0] --tool-path $tools
        if ($LASTEXITCODE) { throw "Could not install NuGetForUnity.Cli $($versions[0])." }
    }
}
$NuGetForUnityPath = (Resolve-Path -LiteralPath $NuGetForUnityPath).Path

# Include unpublished versions, particularly when CI is running on a pull request.
if (!$PackageSource) {
    $PackageSource = Join-Path $work 'feed'
    foreach ($id in 'Lakona.Rpc.Core', 'Lakona.Rpc.Client', 'Lakona.Rpc.Transport.WebSocket',
        'Lakona.Rpc.Transport.Kcp', 'Lakona.Rpc.Transport.Tcp', 'Lakona.Rpc.Serializer.Json',
        'Lakona.Rpc.Serializer.MemoryPack', 'Lakona.Game.Abstractions', 'Lakona.Game.Client') {
        dotnet pack "$root/src/$id/$id.csproj" -c Release -o $PackageSource --verbosity quiet
        if ($LASTEXITCODE) { throw "Failed to pack $id." }
    }
}
$PackageSource = (Resolve-Path -LiteralPath $PackageSource).Path
$mode = if ($Check) { 'check' } else { 'update' }
dotnet run --project "$PSScriptRoot/Lakona.UnitySamples.csproj" -c Release -- $SamplesRoot $PackageSource $NuGetForUnityPath $mode @Sample
if ($LASTEXITCODE) { throw "Unity sample restore failed ($LASTEXITCODE)." }
