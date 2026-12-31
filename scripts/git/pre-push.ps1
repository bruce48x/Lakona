param(
    [string] $RepositoryRoot,
    [string] $RefUpdatesFile,
    [string] $Remote
)

$ErrorActionPreference = "Stop"
$validationCacheLifetime = [TimeSpan]::FromHours(12)

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (& git rev-parse --show-toplevel).Trim()
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

$RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).ProviderPath

function Read-PushUpdates {
    foreach ($line in Get-Content -LiteralPath $RefUpdatesFile) {
        if ($line -cnotmatch '^\S+ ([0-9a-f]{40}|[0-9a-f]{64}) (\S+) ([0-9a-f]{40}|[0-9a-f]{64})$') {
            throw "Malformed pre-push ref update."
        }
        $object, $destination, $base = $Matches[1], $Matches[2], $Matches[3]
        if ($object -match '^0+$') { continue } # A deletion has no new tree.
        $tip = & git -C $RepositoryRoot rev-parse --verify --end-of-options "$object^{commit}"
        if ($LASTEXITCODE -ne 0 -or !$tip) { throw "Cannot resolve pushed object $object to a commit." }
        [pscustomobject]@{ Tip = $tip; Destination = $destination; Base = $base }
    }
}

function Test-BlogOnlyPush($Updates) {
    $shallow = & git -C $RepositoryRoot rev-parse --is-shallow-repository
    if ($LASTEXITCODE -ne 0 -or $shallow -ne 'false') { return $false }
    $remoteHead = $null
    foreach ($update in $Updates) {
        if (!$update.Destination.StartsWith('refs/heads/', [StringComparison]::Ordinal)) { return $false }
        $tip = $update.Tip
        $base = $update.Base
        if ($base -match '^0+$') {
            # A new branch has no previous tip. Check against the destination's
            # advertised default branch when it is a known ancestor.
            if (!$Remote) { return $false }
            if (!$remoteHead) {
                $advertised = & git -C $RepositoryRoot ls-remote -- $Remote HEAD
                if ($LASTEXITCODE -ne 0 -or $advertised -notmatch '^([0-9a-f]+)\s+HEAD$') { return $false }
                $remoteHead = $Matches[1]
            }
            $base = $remoteHead
        }
        & git -C $RepositoryRoot merge-base --is-ancestor $base $tip
        if ($LASTEXITCODE -ne 0 -or $base -eq $tip) { return $false }
        # Include intermediate changes, merge resolutions and rename sources.
        $outside = & git -C $RepositoryRoot log --full-history -m --no-renames --format= --name-only "$base..$tip" -- ':(top,exclude)blog/**'
        if ($LASTEXITCODE -ne 0 -or $outside) { return $false }
    }
    return $true
}

function Invoke-BlogValidation([string]$Root, [string]$Tip) {
    Write-Host "Validating blog-only push at $Tip"
    & pwsh -NoProfile -File (Join-Path $Root 'scripts/rpc/check-docs-consistency.ps1') -RepositoryRoot $Root
    if ($LASTEXITCODE -ne 0) { throw "Documentation checks failed for $Tip." }
    Push-Location -LiteralPath (Join-Path $Root 'blog')
    try {
        & npm ci --prefer-offline --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "Blog dependency installation failed for $Tip." }
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "Blog build failed for $Tip." }
    } finally {
        Pop-Location
    }
}

function Get-CleanCommit([string]$Root) {
    $head = & git -C $Root rev-parse --verify --quiet HEAD
    if ($LASTEXITCODE -ne 0 -or !$head) { return }
    $changes = & git -C $Root status --porcelain --untracked-files=normal --ignore-submodules=none
    if ($LASTEXITCODE -eq 0 -and !$changes) { return $head }
}

function Assert-ValidationCommit([string]$Root, [string]$Tip) {
    if ($Tip -and (Get-CleanCommit $Root) -cne $Tip) {
        throw "Checkout changed while validating $Tip. No result for this phase can be reused."
    }
}

function Get-ValidationCacheContext([string]$Tip) {
    if (!$Tip) { return }
    # Shared by isolated checkouts, keyed by the actual pushed commit and its selected SDK.
    $gitDirectory = & git -C $RepositoryRoot rev-parse --absolute-git-dir
    if ($LASTEXITCODE -ne 0 -or !$gitDirectory) { return }
    $dotnetVersion = (& dotnet --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or !$dotnetVersion) { return }

    $environmentIdentity = @(
        $dotnetVersion
        $PSVersionTable.PSVersion.ToString()
        [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
    ) -join "`n"
    $identityBytes = [System.Text.Encoding]::UTF8.GetBytes($environmentIdentity)
    $identityHash = [Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData($identityBytes)).ToLowerInvariant()
    $cacheDirectory = Join-Path $gitDirectory "lakona-validation"

    return [pscustomobject]@{
        CacheDirectory = $cacheDirectory
        Prefix = "v2-$Tip-$identityHash"
    }
}

function Test-ValidationStamp {
    param(
        [object]$Context,
        [string]$Phase
    )

    if ($null -eq $Context) {
        return $false
    }

    $stampPath = Join-Path $Context.CacheDirectory "$($Context.Prefix)-$Phase.ok"
    if (-not (Test-Path $stampPath -PathType Leaf)) {
        return $false
    }

    return ((Get-Date).ToUniversalTime() - (Get-Item $stampPath).LastWriteTimeUtc) -le
        $validationCacheLifetime
}

function Write-ValidationStamp {
    param(
        [object]$Context,
        [string]$Phase
    )

    if ($null -eq $Context) {
        return
    }

    New-Item -ItemType Directory -Force -Path $Context.CacheDirectory | Out-Null
    $stampPath = Join-Path $Context.CacheDirectory "$($Context.Prefix)-$Phase.ok"
    Set-Content -LiteralPath $stampPath -Value ([DateTimeOffset]::UtcNow.ToString("O")) -Encoding UTF8
}

function Invoke-CommitValidation([string]$Root, [string]$Tip) {
    Push-Location -LiteralPath $Root
    try {
        $context = Get-ValidationCacheContext $Tip
        foreach ($phase in 'tests', 'local-feed-e2e') {
            Assert-ValidationCommit $Root $Tip
            if ($phase -eq 'tests') {
                $label = 'repository test'
                $scriptPath = Join-Path $Root 'scripts/test.ps1'
                $arguments = @('-RepositoryRoot', $Root)
                $message = 'Running repository tests before push...'
            } else {
                $label = 'local package E2E'
                $scriptPath = Join-Path $Root 'scripts/run-e2e.ps1'
                $arguments = @('-Feed', 'LocalFeed', '-Port', '30000', '-FindAvailablePort')
                $message = 'Running required local package E2E before push...'
            }
            if (!(Test-Path -LiteralPath $scriptPath -PathType Leaf)) { throw "Missing validation script: $scriptPath" }
            if (Test-ValidationStamp $context $phase) {
                Write-Host "Reusing $label result for commit $Tip and toolchain."
                continue
            }

            Write-Host $message
            $timer = [Diagnostics.Stopwatch]::StartNew()
            & pwsh -NoProfile -File $scriptPath @arguments
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            Assert-ValidationCommit $Root $Tip
            Write-ValidationStamp $context $phase
            Write-Host ("{0} passed in {1:F1}s." -f $label, $timer.Elapsed.TotalSeconds)
        }
    } finally {
        Pop-Location
    }
}

function Invoke-IsolatedValidation([string]$Tip, [bool]$BlogOnly) {
    $snapshot = [IO.Directory]::CreateTempSubdirectory('lakona-push-')
    try {
        & git clone --quiet --shared --no-checkout -- $RepositoryRoot $snapshot.FullName
        if ($LASTEXITCODE -ne 0) { throw "Cannot prepare validation checkout for $Tip." }
        $options = if ($BlogOnly) { @('-c', 'lfs.fetchinclude=blog/**') } else { @() }
        & git -C $snapshot.FullName @options checkout --quiet --detach $Tip
        if ($LASTEXITCODE -ne 0) { throw "Cannot check out $Tip for validation." }
        if ($BlogOnly) { Invoke-BlogValidation $snapshot.FullName $Tip }
        else { Invoke-CommitValidation $snapshot.FullName $Tip }
    } finally {
        $path = (Resolve-Path -LiteralPath $snapshot.FullName).ProviderPath
        if ([IO.Path]::GetDirectoryName($path) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
            $snapshot.Name.StartsWith('lakona-push-') -and $path -eq $snapshot.FullName) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
}

if (!$RefUpdatesFile) {
    # Direct invocation still tests the caller's tree. Dirty or unborn checkouts never receive stamps.
    Invoke-CommitValidation $RepositoryRoot (Get-CleanCommit $RepositoryRoot)
    exit 0
}

$updates = @(Read-PushUpdates)
if (!$updates.Count) { exit 0 }
$blogOnly = Test-BlogOnlyPush $updates
foreach ($tip in ($updates.Tip | Select-Object -Unique)) {
    Write-Host "Validating pushed commit $tip"
    if (!$blogOnly -and (Get-CleanCommit $RepositoryRoot) -ceq $tip) {
        Invoke-CommitValidation $RepositoryRoot $tip
    } else {
        Invoke-IsolatedValidation $tip $blogOnly
    }
}
exit 0
