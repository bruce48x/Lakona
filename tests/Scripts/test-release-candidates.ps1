#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
. (Join-Path $repoRoot 'scripts/nuget/ReleaseCandidates.ps1')
. (Join-Path $repoRoot 'scripts/nuget/CandidateRestore.ps1')
. (Join-Path $repoRoot 'scripts/nuget/ReleaseChannel.ps1')

function Assert-CandidateError([string] $Reason, [scriptblock] $Action) {
    try { & $Action | Out-Null }
    catch {
        if (!$_.Exception.Message.Contains($Reason)) { throw }
        return
    }
    throw "Expected rejection for $Reason."
}

function Write-TestPackage([string] $Path, [string] $Metadata, [string] $Data, [string] $Extra = '') {
    $entries = @{ 'Lakona.Test.nuspec' = "<package>$Metadata</package>"; 'lib/net10.0/Lakona.Test.dll' = $Data }
    if ($Extra) { $entries.Add($Extra, 'extra') }
    $archive = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($pair in $entries.GetEnumerator()) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($pair.Key).Open())
            try { $writer.Write($pair.Value) } finally { $writer.Dispose() }
        }
    } finally { $archive.Dispose() }
}

$parent = Join-Path $repoRoot '.tmp'
$root = Join-Path $parent ('candidates-' + [guid]::NewGuid().ToString('N'))
$feed = Join-Path $root 'feed'
$project = Join-Path $root 'src/inner/Lakona.Test'
$spec = Join-Path $root 'obj/Lakona.Test.1.2.3.nuspec'
$source = Join-Path $root 'payload.dll'
$archive = Join-Path $feed 'Lakona.Test.1.2.3.nupkg'
$metadata = '<metadata><id>Lakona.Test</id><version>1.2.3</version></metadata>'
$cache = Join-Path $root 'cache'
$folder = Join-Path $cache 'lakona.test/1.2.3'
$asset = Join-Path $folder 'lib/net10.0/Lakona.Test.dll'
try {
    [void](New-Item -ItemType Directory -Path $feed, $project, (Split-Path $spec), (Split-Path $asset))
    '<Project><PropertyGroup><PackageId>Lakona.Test</PackageId><Version>1.2.3</Version></PropertyGroup></Project>' |
        Set-Content -LiteralPath (Join-Path $project 'nested.csproj')
    $env:RestoreSources = 'default'
    $env:RestorePackagesPath = ''
    $env:RestoreAdditionalProjectSources = $null
    $empty = [Environment]::GetEnvironmentVariable('RestorePackagesPath')
    $previousCache = [Environment]::GetEnvironmentVariable('NUGET_PACKAGES')
    $candidateCache = Join-Path $root 'empty'
    $saved = Enter-LakonaCandidateCache $candidateCache
    try {
        if ($env:NUGET_PACKAGES -cne $candidateCache) { throw 'Candidate cache was not selected.' }
        if ((Test-Path Env:RestoreSources) -or (Test-Path Env:RestorePackagesPath)) { throw 'Inherited source override.' }
    } finally { Exit-LakonaCandidateCache $saved }
    if ([Environment]::GetEnvironmentVariable('NUGET_PACKAGES') -cne $previousCache -or
        $env:RestoreSources -cne 'default' -or (Test-Path Env:RestoreAdditionalProjectSources) -or
        [Environment]::GetEnvironmentVariable('RestorePackagesPath') -cne $empty) {
        throw 'The previous restore environment was changed.'
    }
    Assert-CandidateError 'must be empty' { Enter-LakonaCandidateCache $cache }
    $plan = Get-LakonaPackagePlan $root
    $package = $plan.Packages['Lakona.Test']
    [IO.File]::WriteAllText($source, 'contents')
    $escaped = [Security.SecurityElement]::Escape($source)
    $specXml = '<package>{0}<files><file src="{1}" target="lib\net10.0\Lakona.Test.dll" /></files></package>' -f $metadata, $escaped
    $specXml | Set-Content -LiteralPath $spec
    Write-TestPackage $archive $metadata 'contents'
    $null = Write-LakonaCandidateManifest $plan $root $feed 'revision'
    $manifest = Read-LakonaCandidateManifest $feed 'revision'
    Assert-CandidateError 'incompatible' { Read-LakonaCandidateManifest $feed 'another-revision' }

    $wrong = Join-Path $root 'wrong.nupkg'
    Write-TestPackage $wrong $metadata.Replace('1.2.3', '1.2.4') 'contents'
    Assert-CandidateError 'Unexpected identity' { Assert-LakonaCandidate $package $plan $wrong $spec }
    $extra = Join-Path $root 'extra.nupkg'
    Write-TestPackage $extra $metadata 'contents' 'lib/Extra.dll'
    Assert-CandidateError 'Unexpected asset' { Assert-LakonaCandidate $package $plan $extra $spec }
    $package.References = @('Lakona.Gone')
    Assert-CandidateError 'Missing dependency' { Assert-LakonaCandidate $package $plan $archive $spec }
    $package.References = @()
    $changed = Join-Path $root 'changed.nupkg'
    Write-TestPackage $changed $metadata 'different'
    Assert-CandidateError 'mismatched asset' { Assert-LakonaCandidate $package $plan $changed $spec }

    $cached = Join-Path $folder 'lakona.test.1.2.3.nupkg'
    Copy-Item -LiteralPath $archive -Destination $cached
    Copy-Item -LiteralPath $source -Destination $asset
    $graph = @{
        packageFolders = @{ $cache = @{} }
        libraries = @{ 'Lakona.Test/1.2.3' = @{ type = 'package'; path = 'lakona.test/1.2.3' } }
    }
    $graph | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $project 'project.assets.json')
    Assert-LakonaCandidateRestore $manifest $project "$root/cache/" 'Lakona.Test'
    [IO.File]::WriteAllText($asset, 'different')
    Assert-CandidateError 'Restored asset' { Assert-LakonaCandidateRestore $manifest $project $cache 'Lakona.Test' }
    Copy-Item -LiteralPath $changed -Destination $cached -Force
    Assert-CandidateError 'did not select' { Assert-LakonaCandidateRestore $manifest $project $cache 'Lakona.Test' }

    # A fake V3 source exercises duplicate, failure and delayed-registration
    # outcomes without pushing packages or depending on a live service.
    & {
        function Invoke-RestMethod {
            [CmdletBinding()]
            param($Uri, [int] $TimeoutSec)
            return @{ resources = @(@{ '@type' = 'PackageBaseAddress/3.0.0'; '@id' = 'https://feed.invalid/content/' }) }
        }
        $registry = @{ status = 404; archive = $archive; requests = 0 }
        function Invoke-WebRequest {
            [CmdletBinding()]
            param($Uri, $OutFile, [switch] $PassThru, [switch] $SkipHttpErrorCheck, [int] $TimeoutSec)
            if ($Uri -cne 'https://feed.invalid/content/lakona.test/1.2.3/lakona.test.1.2.3.nupkg') {
                throw "Unexpected content address $Uri."
            }
            $registry.requests++
            if ($registry.status -eq 200) { Copy-Item -LiteralPath $registry.archive -Destination $OutFile -Force }
            return @{ StatusCode = $registry.status }
        }
        function Start-Sleep([int] $Seconds) { $registry.status = 200 }

        $endpoint = Get-LakonaContentEndpoint 'https://feed.invalid/v3/index.json'
        $release = New-LakonaReleaseFeed $root $feed "$root/new" $endpoint 'revision' '' "$root/check"
        $digest = (Get-FileHash "$root/new/candidates.json").Hash
        $tested = Get-VerifiedRelease "$root/new" 'revision' $digest
        if (!$tested.packages[0].publish) { throw 'Fresh package was skipped.' }
        Assert-CandidateError 'tested manifest' { Get-VerifiedRelease "$root/new" 'revision' 'other' }
        Assert-CandidateError 'No publication decision' {
            Get-VerifiedRelease $feed 'revision' (Get-FileHash "$feed/candidates.json").Hash
        }
        Assert-CandidateError 'did not confirm' {
            Confirm-LakonaPublication $release "$root/new" "$root/timeout" $endpoint ([TimeSpan]::Zero)
        }
        $registry.status = 503
        Assert-CandidateError 'HTTP 503' {
            New-LakonaReleaseFeed $root $feed "$root/offline" $endpoint 'revision' '' "$root/error"
        }
        $registry.status = 404
        $registry.requests = 0
        Confirm-LakonaPublication $release "$root/new" "$root/delay" $endpoint
        if ($registry.requests -ne 2) { throw 'Expected a second registration check.' }
        $signed = Join-Path $root 'signed.nupkg'
        Write-TestPackage $signed $metadata 'contents' '.signature.p7s'
        $registry.archive = $signed
        $prior = New-LakonaReleaseFeed $root $feed "$root/reuse" $endpoint 'revision' '' "$root/match"
        if ($prior.packages[0].publish -or $prior.packages[0].sha256 -ne (Get-FileHash $signed).Hash) {
            throw 'Did not select the actual published archive for restore.'
        }
        Confirm-LakonaPublication $release "$root/new" "$root/duplicate" $endpoint
        foreach ($different in @($wrong, $changed, $extra)) {
            $registry.archive = $different
            $case = [IO.Path]::GetFileNameWithoutExtension($different)
            Assert-CandidateError 'Different content' {
                New-LakonaReleaseFeed $root $feed "$root/$case-pre" $endpoint 'revision' '' "$root/$case-get"
            }
            Assert-CandidateError 'Different content' {
                Confirm-LakonaPublication $release "$root/new" "$root/$case-post" $endpoint
            }
        }
        Copy-Item -LiteralPath $changed -Destination "$root/new/extra.nupkg"
        Assert-CandidateError 'Unexpected archive' { Get-VerifiedRelease "$root/new" 'revision' $digest }
    }

    # Simulate a dependency rebuilt at a later revision with unchanged sources.
    # The binary exception only applies after both history checks succeed.
    & {
        $origin = 'a' * 40
        $revision = 'b' * 40
        $base = 'c' * 40
        $provenance = @{ commits = @(); changed = 0; guard = 0; guardExit = 0 }
        function git {
            if ($args[2] -eq 'merge-base') {
                $provenance.commits += $args[-1]
                $global:LASTEXITCODE = 0
            } elseif ($args[3] -eq 'diff') {
                $global:LASTEXITCODE = $provenance.changed
            } else { throw "Unexpected Git invocation $args." }
        }
        [void](New-Item -ItemType Directory -Path "$root/scripts/git")
        @'
param($RepositoryRoot, $Scope, $Mode, $Base, $Head)
if ($Scope -ne 'packages' -or $Mode -ne 'commits' -or $Base -ne $origin -or $Head -ne $revision) {
    throw 'Unexpected guard arguments.'
}
$provenance.guard++
exit $provenance.guardExit
'@ | Set-Content "$root/scripts/git/version-guard.ps1"
        $fresh = Get-LakonaArchive $archive
        $old = Get-LakonaArchive $changed
        $fresh.Metadata = $metadata.Replace('</metadata>', "<repository commit='$revision' /></metadata>")
        $old.Metadata = $metadata.Replace('</metadata>', "<repository commit='$origin' /></metadata>")
        $target = Join-Path $project 'nested.csproj'
        $verified = @{}
        Assert-LakonaPriorRelease $fresh $old $target $root $revision $base $verified
        if ($provenance.guard -ne 1 -or ($provenance.commits -join ',') -cne "$base,$revision") {
            throw 'Both release tips and package inputs must be verified.'
        }
        $provenance.changed = 1
        Assert-CandidateError 'Project declaration' {
            Assert-LakonaPriorRelease $fresh $old $target $root $revision $base $verified
        }
        $provenance.changed = 0
        $provenance.guardExit = 1
        Assert-CandidateError 'Release inputs changed' {
            Assert-LakonaPriorRelease $fresh $old $target $root $revision $base @{}
        }
        $old.Metadata = $fresh.Metadata
        Assert-CandidateError 'Different content' {
            Assert-LakonaPriorRelease $fresh $old $target $root $revision $base @{}
        }
    }

    Move-Item -LiteralPath $archive -Destination (Join-Path $feed 'same-count.nupkg')
    Assert-CandidateError 'Missing candidate' { Write-LakonaCandidateManifest $plan $root $feed 'revision' }
    Copy-Item -LiteralPath $changed -Destination $archive
    Assert-CandidateError 'changed after validation' { Read-LakonaCandidateManifest $feed 'revision' }
    Assert-CandidateError 'package count' { Write-LakonaCandidateManifest $plan $root $feed 'revision' }
    # Check both the E2E process runner and the original release path against
    # the same candidate inputs. This fixture never builds or publishes.
    & {
        function Get-LakonaPackagePlan { return @{ BuildProjects = @($project); Packages = @('fixture') } }
        function Write-LakonaCandidateManifest { return 'fixture' }
        $commands = [Collections.Generic.List[object]]::new()
        $runner = { param([string[]] $Command) $commands.Add($Command) }
        $withRunner = Join-Path $root 'runner case'
        $null = New-LakonaCandidateFeed $root $withRunner (Join-Path $withRunner 'feed') -RunDotNet $runner
        if ($commands.Count -ne 2 -or $commands[0][0] -ne 'build' -or $commands[1][0] -ne 'pack' -or
            $commands[1] -notcontains '--no-restore' -or $commands[1] -notcontains '--no-build' -or
            $commands[0][1] -ne (Join-Path $withRunner 'Candidates.slnx')) { throw 'Invalid bounded command sequence.' }

        $observed = [Collections.Generic.List[string]]::new()
        function dotnet { $observed.Add($args[0]); $script:LASTEXITCODE = 0 }
        $ordinary = Join-Path $root 'release'
        $null = New-LakonaCandidateFeed $root $ordinary (Join-Path $ordinary 'feed')
        if (($observed -join ',') -ne 'build,pack') { throw 'Release command sequence changed.' }

        $broken = Join-Path $root 'broken'
        $commands.Clear()
        Assert-CandidateError 'stage timeout' {
            New-LakonaCandidateFeed $root $broken (Join-Path $broken 'feed') -RunDotNet {
                param($Command)
                $commands.Add($Command)
                throw 'stage timeout'
            }
        }
        if ($commands.Count -ne 1 -or $commands[0][0] -ne 'build') { throw 'Packed after failed build.' }
        $fakeTool = @{ packages = @(@{ id = 'Lakona.Tool'; version = '1.0.0' }) }
        Assert-CandidateError 'install timeout' {
            Install-LakonaCandidateTool $fakeTool $broken (Join-Path $broken 'feed') -RunDotNet {
                param($Command)
                if ($Command[0] -ne 'tool' -or $Command[1] -ne 'install') { throw 'Expected the tool installer.' }
                throw 'install timeout'
            }
        }
    }
    Write-Host 'Lakona candidate contract: PASS'
} finally {
    if (Test-Path -LiteralPath $root) {
        $target = (Resolve-Path -LiteralPath $root).Path
        if ([IO.Path]::GetDirectoryName($target) -cne $parent) { throw "Unexpected test directory $target." }
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
