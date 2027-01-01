param(
    [Parameter(Mandatory)] [string] $Project,
    [string] $Suite = 'Project',
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [string] $ArtifactsPath,
    [string] $ResultsDirectory,
    [string] $ContractResult,
    [switch] $NoBuild,
    [switch] $SerialBuild
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TestEvidence.ps1')
$policy = Get-LakonaTestPolicy $Suite
# The project stem is not the output identity. Evaluate the same configuration
# as dotnet test, independently of the report whose provenance we verify.
$properties = @("-p:Configuration=$Configuration")
if ($ArtifactsPath) {
    $ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)
    $properties += "-p:ArtifactsPath=$ArtifactsPath"
}
if ($SerialBuild) { $properties += '-p:UseSharedCompilation=false' }
$target = & dotnet msbuild $Project -nologo '-getProperty:TargetFileName' @properties
if ($LASTEXITCODE -ne 0 -or $target -isnot [string] -or $target -notmatch '^[^\\/]+\.dll$') {
    throw "Cannot determine a single test TargetFileName for $Project ($Configuration). MSBuild returned '$target'."
}
if (!$ResultsDirectory) {
    $root = if ($ArtifactsPath) { $ArtifactsPath } else { 'artifacts/test' }
    $ResultsDirectory = Join-Path $root "results/$([IO.Path]::GetFileNameWithoutExtension($target))"
}
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
$file = "$Suite-$([guid]::NewGuid().ToString('N')).trx"
$result = Join-Path $ResultsDirectory $file
$options = @(
    '-c', $Configuration, '--logger', 'console;verbosity=minimal', '--logger', "trx;LogFileName=$file",
    '--results-directory', $ResultsDirectory, '--blame-hang-timeout', '5m', '--blame-hang-dump-type', 'none'
)
if ($ArtifactsPath) { $options += @('--artifacts-path', $ArtifactsPath) }
if ($NoBuild) { $options += '--no-build' }
if ($SerialBuild) { $options += @('-m:1', '/nr:false', '/p:UseSharedCompilation=false') }
if ($policy.Filter) { $options += @('--filter', $policy.Filter) }

& dotnet test $Project @options
if ($LASTEXITCODE -ne 0) { throw "dotnet test failed for $Project ($Suite), exit code $LASTEXITCODE." }

$evidence = Assert-LakonaTestRun -Result $result -Assembly $target -Suite $Suite -ContractResult $ContractResult
Write-Host "Verified $($evidence.Passed) passed cases in $result"
if ($Suite -eq 'InMemory' -and $env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "contract=$result" -Encoding utf8
}
