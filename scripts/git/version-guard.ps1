[CmdletBinding()]
param(
    [string] $RepositoryRoot = (Join-Path $PSScriptRoot '../..'),
    [switch] $Prepare,
    [ValidateSet('all', 'packages', 'hub')] [string] $Scope = 'all',
    [ValidateSet('development', 'commits', 'staged', 'worktree')] [string] $Mode = 'development',
    [string] $Base,
    [string] $Head
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest

$root = [IO.Path]::GetFullPath($RepositoryRoot)
$source = Join-Path $root 'scripts/Lakona.VersionGuard'
$build = Join-Path $root 'artifacts/version-guard'
$output = Join-Path $build 'bin/Lakona.VersionGuard/release'
$stamp = Join-Path $build 'prepared.json'
$prepareCommand = 'pwsh -NoProfile -File scripts/git/version-guard.ps1 -Prepare'

function Get-GuardFiles {
    [string[]] $files = @('Directory.Build.props', 'Directory.Build.targets', 'global.json') | ForEach-Object {
        $file = Join-Path $root $_
        if (Test-Path -LiteralPath $file -PathType Leaf) { $file }
    }
    $files += @(Get-ChildItem -LiteralPath $source -Recurse -File |
        Where-Object {
            $_.Extension -in @('.cs', '.csproj', '.props', '.targets') -and
                [IO.Path]::GetRelativePath($source, $_.FullName) -notmatch '(^|[\\/])(obj|bin)[\\/]'
        } | ForEach-Object FullName)
    $files | Sort-Object -CaseSensitive
}

function Get-GuardFingerprint([string[]] $Paths) {
    $records = foreach ($path in $Paths) {
        $relative = [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
        "$relative $((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)"
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($records -join [char]0))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
}

function Get-GuardOutputFingerprint {
    $paths = '.dll', '.deps.json', '.runtimeconfig.json' | ForEach-Object {
        Join-Path $output "Lakona.VersionGuard$_"
    }
    Get-GuardFingerprint $paths
}

try {
    if (-not $Prepare -and -not (Test-Path -LiteralPath $stamp -PathType Leaf)) {
        throw 'The version guard has not been prepared.'
    }
    $inputHash = Get-GuardFingerprint (Get-GuardFiles)
    if ($Prepare) {
        $project = Join-Path $source 'Lakona.VersionGuard.csproj'
        & dotnet build $project -c Release --artifacts-path $build --no-incremental --nologo -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw "Guard build failed ($LASTEXITCODE)." }
        if ($inputHash -ne (Get-GuardFingerprint (Get-GuardFiles))) {
            throw 'Guard inputs changed during preparation.'
        }
        $manifest = @{ Inputs = $inputHash; Outputs = Get-GuardOutputFingerprint } | ConvertTo-Json
        $pending = "$stamp.$([guid]::NewGuid().ToString('N'))"
        [IO.File]::WriteAllText($pending, $manifest)
        [IO.File]::Move($pending, $stamp, $true)
        Write-Host 'Prepared Lakona.VersionGuard.'
        exit 0
    }

    $manifest = Get-Content -LiteralPath $stamp -Raw | ConvertFrom-Json
    if ($inputHash -ne $manifest.Inputs -or (Get-GuardOutputFingerprint) -ne $manifest.Outputs) {
        throw 'The prepared version guard is stale or incomplete.'
    }

    $arguments = @((Join-Path $output 'Lakona.VersionGuard.dll'), $root, $Scope, $Mode)
    if ($Mode -eq 'commits') { $arguments += @($Base, $Head) }
    $raw = & dotnet @arguments
    $code = $LASTEXITCODE
    if ($code -eq 3) { exit 3 }
    if ($code -notin @(0, 1) -or -not $raw) { throw "Guard execution failed or produced no result ($code)." }

    # A successful process alone does not prove any requested check actually ran.
    $result = ($raw -join [Environment]::NewLine) | ConvertFrom-Json
    $expected = if ($Scope -eq 'all') { 'packages,hub' } else { $Scope }
    if ($result.Protocol -ne 1 -or $result.Mode -cne $Mode -or ($result.Checks.Name -join ',') -cne $expected) {
        throw 'Unexpected or incomplete version guard response.'
    }
    $failed = $false
    foreach ($check in $result.Checks) {
        if (-not $check.Base -or -not $check.Head -or $check.Failures -isnot [array] -or
            $check.Succeeded -ne ($check.Failures.Count -eq 0)) {
            throw 'Invalid version guard result.'
        }
        Write-Host "$($check.Name) version guard ($($check.Base) -> $($check.Head))"
        foreach ($failure in $check.Failures) { [Console]::Error.WriteLine($failure) }
        if (-not $check.Succeeded) { $failed = $true }
    }
    if ($code -ne [int]$failed) { throw 'Guard result and exit code disagree.' }
    exit $code
}
catch {
    [Console]::Error.WriteLine("Version guard unavailable. $($_.Exception.Message) Run '$prepareCommand' from the repository root.")
    exit 2
}
