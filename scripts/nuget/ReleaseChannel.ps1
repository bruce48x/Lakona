# Publication uses the public NuGet V3 content endpoint. All local tests
# supply a local reader instead of contacting a registry.
function Get-LakonaContentEndpoint([string] $ServiceIndex) {
    $index = Invoke-RestMethod -Uri $ServiceIndex -TimeoutSec 60 -ErrorAction Stop
    $resource = $index.resources | Where-Object { $_.'@type' -eq 'PackageBaseAddress/3.0.0' } | Select-Object -First 1
    $endpoint = [uri]$resource.'@id'
    if (!$endpoint.IsAbsoluteUri -or $endpoint.Scheme -ne 'https') {
        throw "Could not resolve the NuGet content endpoint from $ServiceIndex."
    }
    return $endpoint.AbsoluteUri.TrimEnd('/')
}

function Get-LakonaRegisteredArchive {
    param([string] $Endpoint, $Package, [string] $Directory)

    # The pack manifest contains NuGet's normalized archive identity.
    $id = $Package.id.ToLowerInvariant()
    $version = $Package.version.ToLowerInvariant()
    $file = $Package.file.ToLowerInvariant()
    $path = Join-Path $Directory $file
    $options = @{ PassThru = $true; SkipHttpErrorCheck = $true; TimeoutSec = 60; ErrorAction = 'Stop' }
    $response = Invoke-WebRequest -Uri "$Endpoint/$id/$version/$file" -OutFile $path @options
    if ($response.StatusCode -eq 404) { return $null }
    if ($response.StatusCode -ne 200) { throw "NuGet returned HTTP $($response.StatusCode) for $file." }
    return $path
}

function Test-LakonaPackageMatch {
    param($Candidate, $Published)

    # Exclude ZIP timestamps, the OPC envelope and repository signatures.
    # Check every application asset and all metadata, including dependencies.
    if ($Candidate.Metadata -cne $Published.Metadata -or $Candidate.Assets.Count -ne $Published.Assets.Count) {
        return $false
    }
    foreach ($name in $Candidate.Assets.Keys) {
        if ($Published.Assets.Keys -cnotcontains $name -or $Candidate.Assets[$name] -cne $Published.Assets[$name]) {
            return $false
        }
    }
    return $true
}

function Assert-LakonaPriorRelease {
    param($Candidate, $Published, [string] $Project, [string] $RepositoryRoot,
        [string] $Revision, [string] $Previous, [hashtable] $Verified)

    $expected = [xml]$Candidate.Metadata
    $prior = [xml]$Published.Metadata
    $origin = [string]$prior.metadata.repository.commit
    $upper = if ($Previous) { $Previous } else { $Revision }
    $conflict = "Different content was published for $($Candidate.Id) $($Candidate.Version)."
    if ($origin -notmatch '^(?:[0-9a-f]{40}|[0-9a-f]{64})$' -or $origin -eq $Revision -or
        $upper -match '^0+$' -or !$expected.metadata.repository) {
        throw $conflict
    }

    # A compiler can embed the source revision in the DLL. An existing
    # dependency may be reused only from a proven, unchanged earlier source.
    $prior.metadata.repository.RemoveAttribute('commit')
    $expected.metadata.repository.RemoveAttribute('commit')
    if ($prior.OuterXml -cne $expected.OuterXml -or $Candidate.Assets.Count -ne $Published.Assets.Count) {
        throw $conflict
    }
    foreach ($name in $Candidate.Assets.Keys) {
        if ($Published.Assets.Keys -cnotcontains $name -or
            ($name -notmatch '\.(dll|pdb)$' -and $Candidate.Assets[$name] -cne $Published.Assets[$name])) {
            throw "$conflict Asset $name."
        }
    }

    if (!$Verified.ContainsKey($origin)) {
        foreach ($tip in @($upper, $Revision) | Select-Object -Unique) {
            git -C $RepositoryRoot merge-base --is-ancestor $origin $tip
            if ($LASTEXITCODE) { throw "$conflict Cannot establish an earlier release." }
        }
        $guard = Join-Path $RepositoryRoot 'scripts/git/version-guard.ps1'
        & $guard -RepositoryRoot $RepositoryRoot -Scope packages -Mode commits -Base $origin -Head $Revision | Out-Host
        if ($LASTEXITCODE) { throw "$conflict Release inputs changed since $origin." }
        $Verified.Add($origin, $true)
    }
    $relative = [IO.Path]::GetRelativePath($RepositoryRoot, $Project).Replace('\', '/')
    git -C $RepositoryRoot --literal-pathspecs diff --quiet $origin $Revision -- $relative
    if ($LASTEXITCODE) { throw "$conflict Project declaration has changed." }
}

function New-LakonaReleaseFeed {
    param([string] $RepositoryRoot, [string] $CandidateFeed, [string] $FeedDir, [string] $Endpoint,
        [string] $Revision, [string] $Previous, [string] $DownloadDir)

    $manifest = Read-LakonaCandidateManifest $CandidateFeed $Revision
    $plan = Get-LakonaPackagePlan $RepositoryRoot
    $originOptions = @{ RepositoryRoot = $RepositoryRoot; Revision = $Revision; Previous = $Previous; Verified = @{} }
    [void](New-Item -ItemType Directory -Path $DownloadDir, $FeedDir -ErrorAction Stop)
    foreach ($record in $manifest.packages) {
        $archive = Join-Path $CandidateFeed $record.file
        $existing = Get-LakonaRegisteredArchive $Endpoint $record $DownloadDir
        $record.publish = !$existing
        if ($existing) {
            $candidate = Get-LakonaArchive $archive
            $published = Get-LakonaArchive $existing
            if (!(Test-LakonaPackageMatch $candidate $published)) {
                Assert-LakonaPriorRelease $candidate $published $plan.Packages[$record.id].Project @originOptions
            }
            $archive = $existing
            $record.sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
            $record.assets = $published.Assets
        }
        Copy-Item -LiteralPath $archive -Destination (Join-Path $FeedDir $record.file)
    }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $FeedDir 'candidates.json') -Encoding utf8
    return Read-LakonaCandidateManifest $FeedDir $Revision
}

function Get-VerifiedRelease {
    param([string] $FeedDir, [string] $Revision, [string] $ExpectedHash)

    $path = Join-Path $FeedDir 'candidates.json'
    if (!$ExpectedHash -or (Get-FileHash -LiteralPath $path -Algorithm SHA256 -ErrorAction Stop).Hash -ne $ExpectedHash) {
        throw "The release manifest differs from the tested manifest at $Revision."
    }
    $manifest = Read-LakonaCandidateManifest $FeedDir $Revision
    foreach ($record in $manifest.packages) {
        if ($record.publish -isnot [bool]) { throw "No publication decision for $($record.id)." }
    }
    return $manifest
}

function Confirm-LakonaPublication {
    param($Manifest, [string] $FeedDir, [string] $DownloadDir, [string] $Endpoint,
        [TimeSpan] $Timeout = [TimeSpan]::FromMinutes(10))

    [void](New-Item -ItemType Directory -Path $DownloadDir -ErrorAction Stop)
    $pending = @($Manifest.packages)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $pending = @(foreach ($record in $pending) {
            $download = Get-LakonaRegisteredArchive $Endpoint $record $DownloadDir
            if (!$download) {
                $record
                continue
            }
            $candidate = Get-LakonaArchive (Join-Path $FeedDir $record.file)
            if (!(Test-LakonaPackageMatch $candidate (Get-LakonaArchive $download))) {
                throw "Different content was published for $($record.file)."
            }
            Write-Host "Confirmed $($record.file) in the registry."
        })
        if (!$pending.Count) { return }
        if ($timer.Elapsed -ge $Timeout) { throw "Registry did not confirm $($pending.file -join ', ')." }
        Start-Sleep -Seconds 10
    } while ($true)
}
