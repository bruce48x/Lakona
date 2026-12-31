param(
    [string] $RepositoryRoot,
    [ValidateSet("Debug", "Release")]
    [string] $Configuration = "Debug"
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (& git rev-parse --show-toplevel).Trim()
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

$repositoryRootPath = [System.IO.Path]::GetFullPath($RepositoryRoot)
$testsRoot = Join-Path $repositoryRootPath "tests"
$artifactsPath = Join-Path $repositoryRootPath "artifacts/test/$($Configuration.ToLowerInvariant())"

if (-not (Test-Path $testsRoot -PathType Container)) {
    throw "Repository tests directory is missing: $testsRoot"
}

# These projects supply processes, Hotfix assemblies and installation payloads
# for other tests. The solution builds them, but they contain no test cases.
$buildOnly = @(
    'Lakona.Game.ProcessTests.App'
    'Lakona.Game.ProcessTests.Hotfix'
    'Lakona.Game.Testing.Fixtures.App'
    'Lakona.Game.Testing.Fixtures.Hotfix'
    'Lakona.Hub.Installation.Fixture'
) | ForEach-Object { Join-Path $testsRoot "$_/$_.csproj" }
$runner = Join-Path $PSScriptRoot 'testing/Invoke-TestSuite.ps1'
$projects = @(
    Get-ChildItem -LiteralPath $testsRoot -Recurse -Filter "*.csproj" -File |
        Where-Object { $_.FullName -notin $buildOnly } |
        Sort-Object FullName
)
if ($projects.Count -eq 0) {
    throw "Repository contains no test projects: $testsRoot"
}

# Also pass the requested configuration to source projects outside the test solution.
$solution = Join-Path $testsRoot "Tests.slnx"
& dotnet build $solution --artifacts-path $artifactsPath -c $Configuration -p:ShouldUnsetParentConfigurationAndPlatform=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running repository test projects sequentially with isolated artifacts..."
$index = 0
foreach ($project in $projects) {
    $index++
    Write-Host "[$index/$($projects.Count)] $($project.FullName)"
    $resultsDirectory = Join-Path $artifactsPath "results/$($project.BaseName)"
    $suite = if ($project.BaseName -eq 'Lakona.RepositoryGuards.Tests') {
        'Repository'
    } elseif ($Configuration -eq 'Release' -and $project.BaseName -eq 'Lakona.Game.Cluster.Rpc.Tests') {
        'ReleaseClusterRpc'
    } else {
        'Project'
    }
    & $runner -Project $project.FullName -Suite $suite -NoBuild -ArtifactsPath $artifactsPath `
        -Configuration $Configuration -ResultsDirectory $resultsDirectory
}

# Debug uses heap-allocated async state machines. Verify the optimized cache-hit
# allocation contract as well, on the same push/CI path rather than skipping it.
if ($Configuration -eq "Debug") {
    $allocationProject = Join-Path $testsRoot "Lakona.Game.Cluster.Rpc.Tests/Lakona.Game.Cluster.Rpc.Tests.csproj"
    $releaseArtifacts = Join-Path $repositoryRootPath "artifacts/test/release"
    & $runner -Project $allocationProject -Suite CacheAllocation -ArtifactsPath $releaseArtifacts `
        -Configuration Release -ResultsDirectory (Join-Path $releaseArtifacts "results/cache-allocation")
}

exit 0
