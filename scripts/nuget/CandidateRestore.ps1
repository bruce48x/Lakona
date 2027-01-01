# Scope MSBuild overrides to the generated projects. Inherited RestoreSources
# can otherwise override even an explicit NuGet configuration.
function Enter-LakonaCandidateCache([string] $PackageCache) {
    if ((Test-Path -LiteralPath $PackageCache) -and (Get-ChildItem -LiteralPath $PackageCache -Force)) {
        throw "Candidate package cache must be empty at $PackageCache."
    }
    $saved = @{}
    foreach ($name in 'NUGET_PACKAGES', 'RestoreSources', 'RestoreConfigFile',
        'RestoreAdditionalProjectSources', 'RestorePackagesPath', 'RestoreFallbackFolders') {
        # PowerShell coerces $null to an empty string for .NET string parameters.
        $unset = [System.Management.Automation.Language.NullString]::Value
        $saved[$name] = [Environment]::GetEnvironmentVariable($name) ?? $unset
        [Environment]::SetEnvironmentVariable($name, $unset)
    }
    $env:NUGET_PACKAGES = $PackageCache
    return $saved
}

function Exit-LakonaCandidateCache($Saved) {
    foreach ($name in $Saved.Keys) {
        [Environment]::SetEnvironmentVariable($name, $Saved[$name])
    }
}

function Write-LakonaCandidateConfig {
    param(
        [string] $Path,
        [string] $FeedDir,
        [string[]] $DependencySource = @('https://api.nuget.org/v3/index.json')
    )

    $sources = @([string]$FeedDir) + $DependencySource
    $entries = @()
    $mappings = @()
    for ($i = 0; $i -lt $sources.Count; $i++) {
        $source = [Security.SecurityElement]::Escape($sources[$i])
        $key = if ($i -eq 0) { 'local-lakona' } else { "dependency$i" }
        $entries += '    <add key="{0}" value="{1}" />' -f $key, $source
        $pattern = if ($i -eq 0) { 'Lakona.*' } else { '*' }
        $mappings += '    <packageSource key="{0}"><package pattern="{1}" /></packageSource>' -f $key, $pattern
    }
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
$($entries -join [Environment]::NewLine)
  </packageSources>
  <packageSourceMapping>
    <clear />
$($mappings -join [Environment]::NewLine)
  </packageSourceMapping>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
</configuration>
"@ | Set-Content -LiteralPath $Path -Encoding utf8
}

function Assert-LakonaPackageFiles {
    param($Package, [string] $Folder)

    $archive = Join-Path $Folder $Package.file.ToLowerInvariant()
    if (!(Test-Path -LiteralPath $archive -PathType Leaf) -or
        (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $Package.sha256) {
        throw "Restore did not select candidate $($Package.file) in $Folder."
    }
    foreach ($item in $Package.assets.GetEnumerator()) {
        $path = Join-Path $Folder $item.Key
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.Value) {
            throw "Restored asset differs from $($Package.file) at $path."
        }
    }
}

function Install-LakonaCandidateTool {
    param($Manifest, [string] $WorkRoot, [string] $FeedDir, [scriptblock] $RunDotNet)

    $candidate = @($Manifest.packages | Where-Object { $_.id -eq 'Lakona.Tool' })
    if ($candidate.Count -ne 1) { throw 'Expected one Lakona.Tool candidate.' }
    $package = $candidate[0]
    $bin = Join-Path $WorkRoot 'tools'
    $config = Join-Path $WorkRoot 'Tool.NuGet.Config'
    if (Test-Path -LiteralPath $bin) { throw "Tool destination already exists at $bin." }
    Write-LakonaCandidateConfig -Path $config -FeedDir $FeedDir -DependencySource @()
    $install = @('tool', 'install', 'Lakona.Tool', '--tool-path', $bin, '--configfile', $config, '--version', $package.version)
    if ($RunDotNet) { & $RunDotNet $install }
    else {
        dotnet @install | Out-Host
        if ($LASTEXITCODE) { throw "Failed to install $($package.file)." }
    }

    $store = @(Get-ChildItem -LiteralPath (Join-Path $bin '.store') -Recurse -File -Filter '*.nupkg' -Force |
        Where-Object { $_.Name -ieq $package.file })
    if ($store.Count -ne 1) { throw "Missing installed archive for $($package.file)." }
    Assert-LakonaPackageFiles $package $store[0].DirectoryName
    $command = Join-Path $bin $(if ($IsWindows) { 'lakona-tool.exe' } else { 'lakona-tool' })
    if (!(Test-Path -LiteralPath $command -PathType Leaf)) { throw "Tool entry point missing at $command." }
    return $command
}

function Assert-LakonaCandidateRestore {
    param($Manifest, [string] $ProjectRoot, [string] $PackageCache, [string] $RequiredPackage)

    $cache = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($PackageCache))
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    $candidates = @{}
    foreach ($package in $Manifest.packages) { $candidates.Add($package.id, $package) }
    $resolved = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($assets in Get-ChildItem -LiteralPath $ProjectRoot -File -Recurse -Force -Filter 'project.assets.json') {
        $graph = Get-Content -LiteralPath $assets.FullName -Raw | ConvertFrom-Json -AsHashtable -Depth 100
        foreach ($library in $graph.libraries.GetEnumerator()) {
            if ($library.Key -notlike 'Lakona.*/*') { continue }
            $id, $version = $library.Key.Split('/')
            $candidate = $candidates[$id]
            if ($library.Value.type -ne 'package' -or !$candidate -or $candidate.version -cne $version) {
                throw "Unexpected Lakona dependency $($library.Key) in $assets."
            }
            $expected = "$id/$version".ToLowerInvariant()
            $folders = @($graph.packageFolders.Keys)
            if ($library.Value.path -cne $expected -or $folders.Count -ne 1 -or
                ![string]::Equals([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($folders[0])),
                    $cache, $comparison)) {
                throw "Expected isolated restore for $id from $PackageCache in $assets."
            }
            if ($resolved.Add($id)) {
                Assert-LakonaPackageFiles $candidate (Join-Path $PackageCache $expected)
            }
        }
    }
    if (!$resolved.Contains($RequiredPackage)) { throw "No $RequiredPackage package restored under $ProjectRoot." }
    Write-Host "Verified $($resolved.Count) restored Lakona packages under $ProjectRoot."
}

function Assert-LakonaGeneratedSkills {
    param([string] $Source, [string] $Generated)

    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in Get-ChildItem -LiteralPath $Generated -Recurse -File -Force) {
        [void]$files.Add([IO.Path]::GetRelativePath($Generated, $file.FullName))
    }
    if (!$files.Count) { throw "No generated skills at $Generated." }
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File -Force) {
        $name = [IO.Path]::GetRelativePath($Source, $file.FullName)
        if (!$files.Remove($name) -or [IO.File]::ReadAllText($file.FullName) -cne
            [IO.File]::ReadAllText((Join-Path $Generated $name))) {
            throw "Missing or changed generated skill $name."
        }
    }
    if ($files.Count) { throw "Unexpected generated skills $($files -join ', ')." }
}

# A multi-stage container only retains the published outputs. Check the
# package hashes recorded by the SDK and the assemblies that will be loaded.
function Assert-LakonaPublishedServer {
    param($Manifest, [string] $FeedDir, [string] $Output)

    $byName = @{}
    foreach ($package in $Manifest.packages) { $byName.Add("$($package.id)/$($package.version)", $package) }
    foreach ($relative in 'Server.App.deps.json', 'hotfix/Server.Hotfix.deps.json') {
        $file = Join-Path $Output $relative
        $graph = Get-Content -LiteralPath $file -Raw -ErrorAction Stop | ConvertFrom-Json -AsHashtable -Depth 100
        $target = $graph.targets[$graph.runtimeTarget.name]
        $hasServer = $false
        foreach ($library in $graph.libraries.GetEnumerator()) {
            if ($library.Key -notlike 'Lakona.*/*') { continue }
            $candidate = $byName[$library.Key]
            if (!$candidate -or $library.Value.type -ne 'package') {
                throw "Unexpected published dependency $($library.Key) in $file."
            }
            $archive = Join-Path $FeedDir $candidate.file
            $sha = [Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archive))
            if ($library.Value.sha512 -cne ('sha512-' + [Convert]::ToBase64String($sha))) {
                throw "Published dependency differs from $($candidate.file) in $file."
            }
            foreach ($asset in $target[$library.Key].runtime.Keys) {
                if (!$asset.EndsWith('.dll')) { continue }
                $path = Join-Path (Split-Path $file) ([IO.Path]::GetFileName($asset))
                if ($candidate.assets[$asset] -ne (Get-FileHash -LiteralPath $path -Algorithm SHA256 -ErrorAction Stop).Hash) {
                    throw "Published assembly differs from $($candidate.file) at $asset."
                }
                if ($candidate.id -eq 'Lakona.Game.Server') { $hasServer = $true }
            }
        }
        if (!$hasServer) { throw "Missing Lakona.Game.Server runtime in $file." }
    }
}
