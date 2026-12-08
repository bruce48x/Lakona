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

function Get-BlogPushTips {
    if (-not $RefUpdatesFile) { return }
    $shallow = & git -C $RepositoryRoot rev-parse --is-shallow-repository
    if ($LASTEXITCODE -ne 0 -or $shallow -ne 'false') { return }
    $tips = [Collections.Generic.HashSet[string]]::new()
    $remoteHead = $null
    foreach ($line in (Get-Content -LiteralPath $RefUpdatesFile)) {
        if ($line -cnotmatch '^\S+ ([0-9a-f]{40}|[0-9a-f]{64}) refs/heads/\S+ ([0-9a-f]{40}|[0-9a-f]{64})$') { return }
        $tip = $Matches[1]
        $base = $Matches[2]
        if ($tip -match '^0+$') { return }
        if ($base -match '^0+$') {
            # A new branch has no previous tip. Check against the destination's
            # advertised default branch when it is a known ancestor.
            if (-not $Remote) { return }
            if (-not $remoteHead) {
                $advertised = & git -C $RepositoryRoot ls-remote -- $Remote HEAD
                if ($LASTEXITCODE -ne 0 -or $advertised -notmatch '^([0-9a-f]+)\s+HEAD$') { return }
                $remoteHead = $Matches[1]
            }
            $base = $remoteHead
        }
        & git -C $RepositoryRoot merge-base --is-ancestor $base $tip
        if ($LASTEXITCODE -ne 0 -or $base -eq $tip) { return }
        # Include intermediate changes, merge resolutions and rename sources.
        $outside = & git -C $RepositoryRoot log --full-history -m --no-renames --format= --name-only "$base..$tip" -- ':(top,exclude)blog/**'
        if ($LASTEXITCODE -ne 0 -or $outside) { return }
        [void]$tips.Add($tip)
    }
    return $tips
}

function Invoke-BlogValidation([string[]] $Tips) {
    # npm ci and Hugo write into their checkout. Keep the developer's files
    # and dev server separate and check precisely what is going to the remote.
    foreach ($tip in $Tips) {
        $snapshot = [IO.Directory]::CreateTempSubdirectory('lakona-blog-')
        try {
            & git clone --quiet --shared --no-checkout -- $RepositoryRoot $snapshot.FullName
            if ($LASTEXITCODE -ne 0) { throw "Could not prepare the blog validation checkout." }
            & git -C $snapshot.FullName -c 'lfs.fetchinclude=blog/**' checkout --quiet --detach $tip
            if ($LASTEXITCODE -ne 0) { throw "Could not check out $tip for blog validation." }
            Write-Host "Validating blog-only push at $tip"
            & pwsh -NoProfile -File (Join-Path $snapshot.FullName 'scripts/rpc/check-docs-consistency.ps1') -RepositoryRoot $snapshot.FullName
            if ($LASTEXITCODE -ne 0) { throw "Documentation checks failed for $tip." }
            Push-Location -LiteralPath (Join-Path $snapshot.FullName 'blog')
            try {
                & npm ci --prefer-offline --no-audit --no-fund
                if ($LASTEXITCODE -ne 0) { throw "Blog dependency installation failed for $tip." }
                & npm run build
                if ($LASTEXITCODE -ne 0) { throw "Blog build failed for $tip." }
            } finally {
                Pop-Location
            }
        } finally {
            if ($snapshot.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $snapshot.Name.StartsWith('lakona-blog-')) {
                Remove-Item -LiteralPath $snapshot.FullName -Recurse -Force
            }
        }
    }
}

$blogTips = @(Get-BlogPushTips)
if ($blogTips.Count -gt 0) {
    Invoke-BlogValidation $blogTips
    exit 0
}

function Get-ValidationCacheContext {
    $status = (& git -C $RepositoryRoot status --porcelain --untracked-files=normal | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not [string]::IsNullOrWhiteSpace($status)) {
        return $null
    }

    $head = (& git -C $RepositoryRoot rev-parse HEAD | Out-String).Trim()
    $gitDirectory = (& git -C $RepositoryRoot rev-parse --absolute-git-dir | Out-String).Trim()
    $dotnetVersion = (& dotnet --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or
        [string]::IsNullOrWhiteSpace($head) -or
        [string]::IsNullOrWhiteSpace($gitDirectory) -or
        [string]::IsNullOrWhiteSpace($dotnetVersion)) {
        return $null
    }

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
        Prefix = "$head-$identityHash"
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

$cacheContext = Get-ValidationCacheContext

$testScript = Join-Path $RepositoryRoot "scripts/test.ps1"
if (-not (Test-Path $testScript -PathType Leaf)) {
    throw "Repository test script is missing: $testScript"
}

if (Test-ValidationStamp $cacheContext "tests") {
    Write-Host "Reusing repository test result for this clean HEAD and toolchain."
} else {
    Write-Host "Running repository tests before push..."
    $timer = [Diagnostics.Stopwatch]::StartNew()
    & pwsh -NoProfile -File $testScript -RepositoryRoot $RepositoryRoot
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }

    Write-Host ("Repository tests passed in {0:F1}s." -f $timer.Elapsed.TotalSeconds)
    Write-ValidationStamp $cacheContext "tests"
}

$e2eScript = Join-Path $RepositoryRoot ".agents/skills/lakona-e2e-testing/scripts/run-e2e.ps1"
if (-not (Test-Path $e2eScript -PathType Leaf)) {
    throw "Local package E2E script is missing: $e2eScript"
}

if (Test-ValidationStamp $cacheContext "local-feed-e2e") {
    Write-Host "Reusing local package E2E result for this clean HEAD and toolchain."
    exit 0
}

Write-Host "Running required local package E2E before push..."
$timer = [Diagnostics.Stopwatch]::StartNew()
& pwsh -NoProfile -File $e2eScript -Feed LocalFeed -Port 30000 -FindAvailablePort
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host ("Local package E2E passed in {0:F1}s." -f $timer.Elapsed.TotalSeconds)
Write-ValidationStamp $cacheContext "local-feed-e2e"
exit 0
