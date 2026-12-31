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
$versions = Join-Path $build 'versions'
$stamp = Join-Path $build 'current.json'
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

function Get-GuardFingerprint([string[]] $Paths, [string] $RelativeTo = $root) {
    $records = foreach ($path in $Paths) {
        $relative = [IO.Path]::GetRelativePath($RelativeTo, $path).Replace('\', '/')
        "$relative $((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)"
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($records -join [char]0))
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
}

function Get-GuardOutputFingerprint([string] $Directory) {
    $paths = '.dll', '.deps.json', '.runtimeconfig.json' | ForEach-Object {
        Join-Path $Directory "Lakona.VersionGuard$_"
    }
    $paths += Join-Path $Directory 'NuGet.Versioning.dll'
    Get-GuardFingerprint $paths $Directory
}

function Read-GuardPublication {
    if (-not (Test-Path -LiteralPath $stamp -PathType Leaf)) {
        throw 'The version guard has not been prepared.'
    }
    # Hold one snapshot across concurrent publication, including on Windows.
    $stream = [IO.File]::Open($stamp, 'Open', 'Read', [IO.FileShare]'Read, Delete')
    try {
        $reader = [IO.StreamReader]::new($stream)
        try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json }
        finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
    if ($manifest.BuildId -isnot [string] -or $manifest.BuildId -cnotmatch '^[a-f0-9]{32}$') {
        throw 'Invalid version guard publication.'
    }
    return $manifest
}

function Publish-Guard {
    $id = [guid]::NewGuid().ToString('N')
    $staging = Join-Path $build 'staging'
    $stage = Join-Path $staging $id
    $candidate = Join-Path $stage 'candidate'
    $destination = Join-Path $versions $id
    foreach ($directory in @($build, $versions, $staging)) {
        if ([IO.Directory]::CreateDirectory($directory).LinkTarget) {
            throw "Unexpected linked publication directory: $directory"
        }
    }
    $owned = $false
    # Serialize writers only. A failed or interrupted build leaves readers on the old version.
    try {
        $lease = [IO.File]::Open((Join-Path $build 'prepare.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    } catch [IO.IOException] {
        throw "Cannot acquire the preparation lock. Another preparation may be running. $($_.Exception.Message)"
    }
    try {
        $private = New-Item -ItemType Directory -Path $stage -ErrorAction Stop
        if ($private.FullName -ne $stage -or $private.LinkTarget) { throw 'Invalid staging directory.' }
        $owned = $true
        $inputs = Get-GuardFingerprint (Get-GuardFiles)
        $project = Join-Path $source 'Lakona.VersionGuard.csproj'
        $argsBuild = @('build', $project, '-c', 'Release', '--artifacts-path', (Join-Path $stage 'build'),
            '--output', $candidate, '--no-incremental', '--nologo', '-p:NuGetAudit=false', "-p:LakonaGuardBuildId=$id")
        & dotnet @argsBuild
        if ($LASTEXITCODE -ne 0) { throw "Guard build failed ($LASTEXITCODE)." }

        $outputs = Get-GuardOutputFingerprint $candidate
        $response = & dotnet (Join-Path $candidate 'Lakona.VersionGuard.dll') --self-check
        if ($LASTEXITCODE -ne 0 -or -not $response) { throw 'Guard self-check failed.' }
        $identity = ($response -join [Environment]::NewLine) | ConvertFrom-Json
        if ($identity.Protocol -ne 1 -or $identity.BuildId -cne $id -or
            $identity.Scopes -isnot [array] -or $identity.Scopes.Count -ne 2 -or
            $identity.Scopes[0] -cne 'packages' -or $identity.Scopes[1] -cne 'hub') {
            throw 'Unexpected guard self-check identity or capabilities.'
        }

        $pending = Join-Path $stage 'current.json'
        $manifest = @{ BuildId = $id; Inputs = $inputs; Outputs = $outputs } | ConvertTo-Json
        [IO.File]::WriteAllText($pending, $manifest)
        if ($inputs -ne (Get-GuardFingerprint (Get-GuardFiles)) -or
            $outputs -ne (Get-GuardOutputFingerprint $candidate)) {
            throw 'Guard inputs or outputs changed during preparation.'
        }
        # Only the pointer is replaced. A reader may still be launching any previous version.
        [IO.Directory]::Move($candidate, $destination)
        [IO.File]::Move($pending, $stamp, $true)
    } finally {
        $lease.Dispose()
        if ($owned) {
            try {
                $private.Refresh()
                if ($private.Exists -and !$private.LinkTarget -and $private.Parent.FullName -eq $staging) {
                    Remove-Item -LiteralPath $private.FullName -Force -Recurse -ErrorAction Stop
                }
            } catch { Write-Warning "Could not clean up private guard staging directory $stage. $($_.Exception.Message)" }
        }
    }
}

try {
    if ($Prepare) {
        Publish-Guard
        Write-Host 'Prepared Lakona.VersionGuard.'
        exit 0
    }

    $manifest = Read-GuardPublication
    $output = Join-Path $versions $manifest.BuildId
    $inputHash = Get-GuardFingerprint (Get-GuardFiles)
    if ($inputHash -ne $manifest.Inputs -or (Get-GuardOutputFingerprint $output) -ne $manifest.Outputs) {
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
    if ($result.Protocol -ne 1 -or $result.Mode -cne $Mode -or $result.BuildId -cne $manifest.BuildId -or
        $result.Checks -isnot [array] -or $result.Checks.Count -ne $expected.Split(',').Length -or
        ($result.Checks.Name -join ',') -cne $expected) {
        throw 'Unexpected or incomplete version guard response.'
    }
    $failed = $false
    foreach ($check in $result.Checks) {
        if ($check.Succeeded -isnot [bool] -or -not $check.Base -or -not $check.Head -or $check.Failures -isnot [array] -or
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
