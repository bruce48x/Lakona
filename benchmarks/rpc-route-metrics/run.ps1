param(
    [string] $Baseline = 'ec121102ea3d41e7b765d772d8c1fa53cefab5f0',
    [string] $OutputDirectory = 'artifacts/ops-002/benchmark',
    [switch] $VerifyOnly
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$fixedCommit = '4bb0fc00db16ab71779a0f5b287d828502951015'
$inputs = @(
    'Directory.Build.props', 'global.json', 'src/Lakona.Rpc.Analyzers',
    'src/Lakona.Rpc.Core', 'src/Lakona.Rpc.Server',
    'src/Lakona.Rpc.Serializer.Json', 'src/Lakona.Rpc.Transport.Loopback'
)

function Resolve-MetricsCommit([string] $Revision) {
    $commit = git -C $root rev-parse --verify --end-of-options "$Revision^{commit}"
    if ($LASTEXITCODE -ne 0) {
        throw "Cannot resolve $Revision. Use a checkout containing the OPS-002 fix and its parent."
    }
    return $commit
}

$commits = [ordered]@{
    baseline = Resolve-MetricsCommit $Baseline
    candidate = Resolve-MetricsCommit $fixedCommit
}
if ($commits.baseline -ne (Resolve-MetricsCommit "$fixedCommit^")) {
    throw "Only the OPS-002 parent ec121102 is supported as baseline. Got $($commits.baseline)."
}

# Each invocation owns both snapshots, the common workload and every result.
$destination = [System.IO.Path]::GetFullPath($OutputDirectory, $root)
$output = Join-Path $destination ([guid]::NewGuid().ToString('N'))
$workload = Join-Path $output 'workload'
New-Item -ItemType Directory -Path $workload -Force | Out-Null
Write-Host "Route metrics output: $output"
$hashes = [ordered]@{}
foreach ($file in 'Program.cs', 'RpcRouteMetrics.csproj', 'BenchmarkAccess.targets') {
    $source = if ($file -eq 'BenchmarkAccess.targets') { Split-Path $PSScriptRoot } else { $PSScriptRoot }
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $workload
    $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $workload $file)).Hash
}

$manifest = [ordered]@{
    status = 'incomplete'
    verifyOnly = [bool] $VerifyOnly
    commits = $commits
    sdk = $null
    workloadSha256 = $hashes
    snapshotSha256 = [ordered]@{}
    runs = @()
}
$manifestPath = Join-Path $output 'manifest.json'
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath

foreach ($variant in $commits.Keys) {
    $commit = $commits[$variant]
    $archive = Join-Path $output "$variant.zip"
    $snapshot = Join-Path $output $variant
    git -C $root archive --format=zip "--output=$archive" $commit -- @inputs
    if ($LASTEXITCODE -ne 0) { throw "Cannot extract $variant at $commit." }
    $manifest.snapshotSha256[$variant] = (Get-FileHash -LiteralPath $archive).Hash
    [System.IO.Compression.ZipFile]::ExtractToDirectory($archive, $snapshot)
    $project = Join-Path $snapshot 'benchmarks/rpc-route-metrics'
    New-Item -ItemType Directory -Path $project -Force | Out-Null
    foreach ($file in $hashes.Keys) {
        Copy-Item -LiteralPath (Join-Path $workload $file) -Destination $project
        if ((Get-FileHash -LiteralPath (Join-Path $project $file)).Hash -ne $hashes[$file]) {
            throw "Workload changed while preparing $variant."
        }
    }

    Push-Location $snapshot
    try {
        $sdk = dotnet --version
        if ($LASTEXITCODE -ne 0) { throw "Cannot select the SDK for $variant." }
        if ($manifest.sdk -and $manifest.sdk -ne $sdk) { throw 'The two variants selected different SDKs.' }
        $manifest.sdk = $sdk
        $baselineBuild = $variant -eq 'baseline'
        dotnet build (Join-Path $project 'RpcRouteMetrics.csproj') -c Release -m:1 --artifacts-path (Join-Path $snapshot 'build') `
            "-p:CustomAfterMicrosoftCommonTargets=$project/BenchmarkAccess.targets" -p:LakonaBenchmark=RpcRouteMetrics `
            -p:UseSharedCompilation=false -p:NuGetAudit=false "-p:UseBaseline=$baselineBuild"
        if ($LASTEXITCODE -ne 0) { throw "$variant build failed at $commit." }
    }
    finally { Pop-Location }
}

$previousTiering = $env:DOTNET_TieredCompilation
try {
    $env:DOTNET_TieredCompilation = '0'
    $pairs = if ($VerifyOnly) { 1 } else { 3 }
    $mode = if ($VerifyOnly) { 'verify' } else { 'measure' }
    for ($pair = 0; $pair -lt $pairs; $pair++) {
        $order = if ($pair % 2 -eq 0) { @('baseline', 'candidate') } else { @('candidate', 'baseline') }
        foreach ($variant in $order) {
            $result = Join-Path $output "$variant-$pair.json"
            $binary = Join-Path $output "$variant/build/bin/RpcRouteMetrics/release/Lakona.Benchmarks.RpcRouteMetrics.dll"
            dotnet $binary $result $mode $variant | Tee-Object -FilePath (Join-Path $output "$variant-$pair.log")
            if ($LASTEXITCODE -ne 0) { throw "$variant benchmark failed." }
            $samples = @(Get-Content -LiteralPath $result -Raw | ConvertFrom-Json)
            $expected = if ($VerifyOnly) { 6 } else { 22 }
            if ($samples.Count -ne $expected) { throw "Incomplete $variant report." }
            $manifest.runs += [ordered]@{
                variant = $variant
                pair = $pair
                result = Split-Path $result -Leaf
                sha256 = (Get-FileHash -LiteralPath $result).Hash
            }
        }
    }
    $manifest.status = 'complete'
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath
}
finally { $env:DOTNET_TieredCompilation = $previousTiering }
