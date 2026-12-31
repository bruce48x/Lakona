#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
. (Join-Path $repoRoot 'scripts/nuget/ReleaseCandidates.ps1')
. (Join-Path $repoRoot 'scripts/nuget/CandidateRestore.ps1')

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
    $saved = Enter-LakonaCandidateCache (Join-Path $root 'empty')
    try {
        if ((Test-Path Env:RestoreSources) -or (Test-Path Env:RestorePackagesPath)) { throw 'Inherited source override.' }
    } finally { Exit-LakonaCandidateCache $saved }
    if ($env:RestoreSources -cne 'default' -or (Test-Path Env:RestoreAdditionalProjectSources) -or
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

    Move-Item -LiteralPath $archive -Destination (Join-Path $feed 'same-count.nupkg')
    Assert-CandidateError 'Missing candidate' { Write-LakonaCandidateManifest $plan $root $feed 'revision' }
    Copy-Item -LiteralPath $changed -Destination $archive
    Assert-CandidateError 'changed after validation' { Read-LakonaCandidateManifest $feed 'revision' }
    Assert-CandidateError 'package count' { Write-LakonaCandidateManifest $plan $root $feed 'revision' }
    Write-Host 'Lakona candidate contract: PASS'
} finally {
    if (Test-Path -LiteralPath $root) {
        $target = (Resolve-Path -LiteralPath $root).Path
        if ([IO.Path]::GetDirectoryName($target) -cne $parent) { throw "Unexpected test directory $target." }
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
