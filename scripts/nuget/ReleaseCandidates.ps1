# Shared by local smoke tests, generated Godot projects and release CI.
# Project declarations are the expected identities. MSBuild supplies the
# evaluated dependencies and the source-to-package map for each archive.
function Get-LakonaPackagePlan {
    param([Parameter(Mandatory)] [string] $RepositoryRoot)

    $projects = @{}
    $packages = [ordered]@{}
    $inputs = @{}
    $src = Join-Path $RepositoryRoot 'src'
    foreach ($file in Get-ChildItem -LiteralPath $src -Recurse -Filter '*.csproj' -File | Sort-Object FullName) {
        if ([IO.Path]::GetRelativePath($src, $file.FullName) -match '(^|[\\/])(obj|bin)[\\/]') { continue }
        $xml = [xml]::new()
        $xml.Load($file.FullName)
        if (([string]$xml.SelectSingleNode('/Project/PropertyGroup/IsPackable').InnerText).Trim() -eq 'false') { continue }
        $id = ([string]$xml.SelectSingleNode('/Project/PropertyGroup/PackageId').InnerText).Trim()
        $version = ([string]$xml.SelectSingleNode('/Project/PropertyGroup/Version').InnerText).Trim()
        if (!$id -or !$version) { throw "Expected an explicit PackageId and Version in $file." }
        $projects.Add($file.FullName, $id)
        $packages.Add($id, [pscustomobject]@{
            Id = $id
            Version = $version
            Project = $file.FullName
            References = @($xml.SelectNodes('/Project/ItemGroup/ProjectReference') | Where-Object {
                $_.PrivateAssets -ne 'all' -and $_.ReferenceOutputAssembly -ne 'false'
            } | ForEach-Object { [IO.Path]::GetFullPath($_.Include.Replace('\', '/'), $file.DirectoryName) })
        })
        foreach ($inputProject in $xml.SelectNodes("/Project/ItemGroup/PackageInputProject")) {
            $path = [IO.Path]::GetFullPath($inputProject.Include.Replace('\', '/'), $file.DirectoryName)
            if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing package input project $path." }
            $inputs[$path] = $true
        }
    }

    if (!$packages.Count) { throw "No packages found under $src." }
    foreach ($package in $packages.Values) {
        $package.References = @($package.References | ForEach-Object { if ($projects.ContainsKey($_)) { $projects[$_] } })
    }
    return [pscustomobject]@{
        Packages = $packages
        BuildProjects = @(($projects.Keys + $inputs.Keys) | Sort-Object -Unique)
    }
}

function Get-LakonaArchive {
    param([Parameter(Mandatory)] [string] $Path)

    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $metadata = $null
        $assets = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if ($name -cmatch '^(_rels/\.rels|\[Content_Types\]\.xml|package/services/metadata/core-properties/[^/]+\.psmdcp|\.signature\.p7s)$') {
                continue
            }
            $stream = $entry.Open()
            try {
                if ($name -match '^[^/]+\.nuspec$') {
                    if ($metadata) { throw "Duplicate package manifest in $Path." }
                    $spec = [xml]::new()
                    $spec.Load($stream)
                    $metadata = $spec.package.metadata
                    if (!$metadata.id -or !$metadata.version -or "$($metadata.id).nuspec" -cne $name) {
                        throw "Invalid package identity in $Path."
                    }
                } else {
                    $assets.Add($name, (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash)
                }
            } finally { $stream.Dispose() }
        }

        if (!$metadata -or !$assets.Count) { throw "Missing metadata or payload in $Path." }
        # NuGet selects a schema namespace when serializing the final nuspec.
        $xml = $metadata.OuterXml.Replace((' xmlns="' + $metadata.NamespaceURI + '"'), '')
        return [pscustomobject]@{
            Id = [string]$metadata.id
            Version = [string]$metadata.version
            Metadata = $xml
            Assets = $assets
            Dependencies = @($metadata.SelectNodes(".//*[local-name()='dependency']") | Where-Object {
                $_.id -like 'Lakona.*'
            } | ForEach-Object { [pscustomobject]@{ Id = $_.id; Version = $_.version } })
        }
    } finally { $archive.Dispose() }
}

function Assert-LakonaCandidate {
    param($Package, $Plan, [string] $Path, [string] $BuildSpec)

    $actual = Get-LakonaArchive $Path
    if ($actual.Id -cne $Package.Id -or $actual.Version -cne $Package.Version) {
        throw "Unexpected identity $($actual.Id) $($actual.Version) in $Path."
    }
    $xml = [xml]::new()
    $xml.Load($BuildSpec)
    $metadata = $xml.package.metadata
    if ($actual.Metadata -cne $metadata.OuterXml.Replace((' xmlns="' + $metadata.NamespaceURI + '"'), '')) {
        throw "Packaged metadata differs from the build manifest for $Path."
    }
    foreach ($dependency in $actual.Dependencies) {
        $expected = $Plan.Packages[$dependency.Id]
        if (!$expected -or $expected.Version -cne $dependency.Version) {
            throw "Unexpected dependency $($dependency.Id) $($dependency.Version) in $Path."
        }
    }
    foreach ($reference in $Package.References) {
        if ($reference -notin $actual.Dependencies.Id) { throw "Missing dependency $reference in $Path." }
    }

    $files = @($xml.SelectNodes("/*[local-name()='package']/*[local-name()='files']/*[local-name()='file']"))
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($file in $files) {
        $target = $file.target.Replace('\', '/').TrimStart('/')
        if (!$seen.Add($target) -or !$actual.Assets.ContainsKey($target) -or
            $actual.Assets[$target] -ne (Get-FileHash -LiteralPath $file.src -Algorithm SHA256 -ErrorAction Stop).Hash) {
            throw "Missing, duplicated or mismatched asset $target in $Path."
        }
    }
    foreach ($asset in $actual.Assets.Keys) {
        if (!$seen.Contains($asset)) { throw "Unexpected asset $asset in $Path." }
    }
    if (!($actual.Assets.Keys | Where-Object { $_ -like '*.dll' })) { throw "No assembly in $Path." }

    return [ordered]@{
        id = $Package.Id
        version = $Package.Version
        file = [IO.Path]::GetFileName($Path)
        sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
        dependencies = $actual.Dependencies
        assets = $actual.Assets
    }
}

function Write-LakonaCandidateManifest {
    param($Plan, [string] $BuildRoot, [string] $FeedDir, [string] $Revision)

    $specs = @{}
    foreach ($spec in Get-ChildItem (Join-Path $BuildRoot 'obj') -Recurse -File -Filter '*.nuspec') {
        $specs.Add($spec.BaseName, $spec.FullName)
    }
    $archives = @(Get-ChildItem -LiteralPath $FeedDir -Recurse -Filter '*.nupkg' -File)
    if ($archives.Count -ne $Plan.Packages.Count) { throw "Unexpected package count in $FeedDir." }

    $records = foreach ($package in $Plan.Packages.Values) {
        $name = "$($package.Id).$($package.Version)"
        $archive = Join-Path $FeedDir "$name.nupkg"
        if (!$specs.ContainsKey($name) -or !(Test-Path -LiteralPath $archive -PathType Leaf)) {
            throw "Missing candidate or build manifest for $name."
        }
        Assert-LakonaCandidate $package $Plan $archive $specs[$name]
    }

    $manifest = [ordered]@{ schema = 1; revision = $Revision; packages = @($records) }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $FeedDir 'candidates.json') -Encoding utf8
    return $manifest
}

function Read-LakonaCandidateManifest {
    param([string] $FeedDir, [string] $Revision)

    $manifest = Get-Content -LiteralPath (Join-Path $FeedDir 'candidates.json') -Raw -ErrorAction Stop | ConvertFrom-Json -AsHashtable
    if ($manifest.schema -ne 1 -or !$manifest.packages.Count -or ($Revision -and $manifest.revision -cne $Revision)) {
        throw "Missing or incompatible candidate manifest for $Revision in $FeedDir."
    }
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($record in $manifest.packages) {
        $name = "$($record.id).$($record.version).nupkg"
        if (!$ids.Add($record.id) -or $name -cne $record.file -or $name -match '[\\/]' -or !$files.Add($name)) {
            throw "Invalid or duplicate candidate $name."
        }
        $archive = Join-Path $FeedDir $name
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256 -ErrorAction Stop).Hash -ne $record.sha256) {
            throw "Candidate changed after validation: $name."
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath $FeedDir -Recurse -Filter '*.nupkg' -File) {
        if (!$files.Remove([IO.Path]::GetRelativePath($FeedDir, $file.FullName))) {
            throw "Unexpected archive $file."
        }
    }
    if ($files.Count) { throw "Missing archives in $FeedDir." }
    return $manifest
}

function New-LakonaCandidateFeed {
    param([string] $RepositoryRoot, [string] $WorkRoot, [string] $FeedDir, [string] $Revision,
          [scriptblock] $RunDotNet)

    $plan = Get-LakonaPackagePlan $RepositoryRoot
    $buildRoot = Join-Path $WorkRoot 'release-build'
    $packSolution = Join-Path $WorkRoot 'Candidates.slnx'
    if ((Test-Path -LiteralPath $buildRoot) -or (Test-Path -LiteralPath $FeedDir)) {
        throw "Candidate feed and build outputs must be fresh in $WorkRoot."
    }
    [void](New-Item -ItemType Directory -Path $buildRoot, $FeedDir -ErrorAction Stop)
    $projects = foreach ($project in $plan.BuildProjects) {
        $path = [IO.Path]::GetRelativePath($WorkRoot, $project).Replace('\', '/')
        '  <Project Path="' + [Security.SecurityElement]::Escape($path) + '" />'
    }
    (@('<Solution>') + $projects + '</Solution>') | Set-Content -LiteralPath $packSolution -Encoding utf8

    Write-Host "Building $($plan.BuildProjects.Count) projects for $($plan.Packages.Count) candidate packages."
    $build = @('build', $packSolution, '-c', 'Release', '--artifacts-path', $buildRoot, '--nologo', '-v', 'q')
    $pack = @('pack', $packSolution, '-c', 'Release', '--artifacts-path', $buildRoot, '-o', $FeedDir,
              '--no-build', '--no-restore', '--nologo', '-v', 'q')
    foreach ($command in $build, $pack) {
        if ($RunDotNet) { & $RunDotNet $command }
        else {
            dotnet @command | Out-Host
            if ($LASTEXITCODE) { throw "Failed to $($command[0]) $packSolution." }
        }
    }
    return Write-LakonaCandidateManifest $plan $buildRoot $FeedDir $Revision
}
