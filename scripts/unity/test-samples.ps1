#Requires -Version 7.0
# Test only clean copies. Neither a warm Library nor an existing Assets/Packages may hide a missing input.
[CmdletBinding()]
param(
    [ValidateSet("Game.Unity.Agar", "Game.Unity.MMO", "Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.MemoryPack.Kcp")]
    [string[]]$Sample = @("Game.Unity.Agar", "Game.Unity.MMO", "Rpc.Unity.Json.Websocket", "Rpc.Unity.MemoryPack.Tcp", "Rpc.Unity.MemoryPack.Kcp"),
    [switch]$ShutdownOnly,
    [string]$UnityPath = $env:UNITY_PATH,
    [string]$NuGetForUnityPath,
    [string]$PackageSource,
    [ValidateRange(30, 3600)]
    [int]$TimeoutSeconds = 600
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "../..")).Path
$samplesRoot = Join-Path $repoRoot "samples"
$fixture = "Lakona.SampleTests.TesterShutdownTests"
$sharedTests = @(
    "$fixture.Disable_during_login_releases_the_connection",
    "$fixture.Destroy_during_poll_releases_the_connection",
    "$fixture.Disable_during_send_cancels_the_inflight_write",
    "$fixture.Shutdown_during_connect_disposes_after_connect_returns"
)
$fixtureRoot = Join-Path $repoRoot "tests/Unity/RpcSampleShutdown"
$runRoot = Join-Path $repoRoot ".tmp/ut/$([guid]::NewGuid().ToString('N').Substring(0, 12))"

function Invoke-BoundedProcess([string]$Executable, [string[]]$Arguments, [string]$WorkingDirectory) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            throw "Timed out after $TimeoutSeconds seconds running $Executable in $WorkingDirectory."
        }
        if ($process.ExitCode -ne 0) {
            throw "$Executable exited with code $($process.ExitCode) in $WorkingDirectory. See $editorLog and $results."
        }
    }
    finally {
        if (-not $process.HasExited) { $process.Kill($true) }
        $process.Dispose()
    }
}

if (-not $UnityPath -and $IsWindows) {
    $versionFile = Join-Path $samplesRoot "$($Sample[0])/Client/ProjectSettings/ProjectVersion.txt"
    $version = (Select-String -LiteralPath $versionFile '^m_EditorVersion: (.+)$').Matches.Groups[1].Value.Trim()
    $UnityPath = Join-Path $env:ProgramFiles "Unity/Hub/Editor/$version/Editor/Unity.exe"
}
if (-not $UnityPath -or -not (Test-Path -LiteralPath $UnityPath -PathType Leaf)) {
    throw "Set UNITY_PATH or pass -UnityPath with the path to the sample's Unity editor executable."
}
$UnityPath = (Resolve-Path -LiteralPath $UnityPath).Path
$null = New-Item -Path $runRoot -ItemType Directory
Write-Host "Test artifacts: $runRoot"
Copy-Item -LiteralPath (Join-Path $samplesRoot "Common") -Destination $runRoot -Recurse

foreach ($name in $Sample) {
    $source = Join-Path $samplesRoot $name
    $copy = Join-Path $runRoot $name
    $client = Join-Path $copy "Client"
    $null = New-Item -ItemType Directory -Path $client, (Join-Path $copy "Shared")
    Get-ChildItem -Force -LiteralPath (Join-Path $source "Shared") |
        Where-Object Name -NotIn @("bin", "obj") |
        Copy-Item -Destination (Join-Path $copy "Shared") -Recurse
    foreach ($directory in @("Packages", "ProjectSettings")) {
        Copy-Item -LiteralPath (Join-Path $source "Client/$directory") -Destination $client -Recurse
    }
    $assets = New-Item -Path "$client/Assets" -ItemType Directory
    Get-ChildItem -Force -LiteralPath "$source/Client/Assets" |
        Where-Object Name -NotIn @("Packages", "Packages.meta") |
        Copy-Item -Destination $assets.FullName -Recurse
    if ($name -notlike "Rpc.*") { continue }
    Copy-Item -LiteralPath $fixtureRoot -Destination (Join-Path $client "Assets/RpcSampleShutdown") -Recurse
    if ($name -eq "Rpc.Unity.MemoryPack.Tcp") {
        Copy-Item -LiteralPath (Join-Path $repoRoot "tests/Unity/RpcTcpSampleShutdownTests.cs") -Destination (Join-Path $client "Assets/RpcSampleShutdown")
    }
}

& "$PSScriptRoot/restore-samples.ps1" -Check -Sample $Sample -SamplesRoot $runRoot `
    -NuGetForUnityPath $NuGetForUnityPath -PackageSource $PackageSource

function Invoke-UnityTests([string]$Mode, [string]$Filter, [string[]]$Expected) {
    $results = Join-Path $copy "$Mode.xml"
    $editorLog = Join-Path $copy "$Mode.log"
    $arguments = @("-batchmode", "-nographics", "-projectPath", $client,
        "-runTests", "-testPlatform", $Mode, "-testResults", $results, "-logFile", $editorLog)
    if ($Filter) { $arguments += @("-testFilter", $Filter) }
    Write-Host "Running $name $Mode ($editorLog)"
    Invoke-BoundedProcess $UnityPath $arguments $copy
    [xml]$xml = Get-Content -LiteralPath $results -Raw
    $run = $xml.DocumentElement
    $cases = @($xml.SelectNodes("/test-run//test-case"))
    if ($run.result -ne "Passed" -or $cases.Count -eq 0 -or $run.passed -ne $run.total -or
        $run.failed -ne "0" -or $run.skipped -ne "0" -or $run.inconclusive -ne "0" -or
        ($Expected.Count -and $Mode -eq "PlayMode" -and $cases.Count -ne $Expected.Count)) {
        throw "$name did not complete all $Mode tests. See $results and $editorLog."
    }
    foreach ($testName in $Expected) {
        $passed = @($cases | Where-Object { $_.fullname -eq $testName -and $_.result -eq "Passed" })
        if ($passed.Count -ne 1) { throw "Expected one passing result for $testName in $results." }
    }
    Write-Host "$name passed $($cases.Count) $Mode tests."
}

foreach ($name in $Sample) {
    $copy = Join-Path $runRoot $name
    $client = Join-Path $copy "Client"
    $isRpc = $name -like "Rpc.*"
    if (!$ShutdownOnly) {
        $editCases = @()
        if ($isRpc) {
            $editCases = @("CompressionOnly_Roundtrip", "EncryptionOnly_Roundtrip", "CompressionAndEncryption_Roundtrip") |
                ForEach-Object { "Tests.Editor.Rpc.TransportSecurityTests.$_" }
        }
        Invoke-UnityTests "EditMode" "" $editCases
    }
    if ($isRpc) {
        $expected = $sharedTests
        if ($name -eq "Rpc.Unity.MemoryPack.Tcp") {
            $expected += "$fixture.Disable_during_tcp_login_closes_the_socket_without_a_reply"
        }
        Invoke-UnityTests "PlayMode" $fixture $expected
    }
    elseif ($name -eq "Game.Unity.Agar") {
        Invoke-UnityTests "PlayMode" "SampleClient.Gameplay.Tests.SinglePlayerSmokeTests" @()
    }
    else {
        Invoke-UnityTests "PlayMode" "Game.Unity.MMO.Client.Tests.MmoPresentationTests" @()
    }
}
