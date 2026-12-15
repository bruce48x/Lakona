#Requires -Version 7.0
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$target = Join-Path $repoRoot 'scripts/game/ci/test-agar-three-node.ps1'
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($target, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -ne 0) { throw "Could not parse $target" }
foreach ($name in @('Wait-Until', 'Run-UnityPlayModeTest', 'Get-DockerPublishedPorts', 'Assert-RequiredPortsAvailable', 'Enter-TestRunLock', 'Assert-TestProject', 'Write-TopologyEvent')) {
    $definition = $ast.Find({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $true)
    if ($null -eq $definition) { throw "Missing function $name" }
    Invoke-Expression $definition.Extent.Text
}

# Exercise the production traffic wait without launching Unity or Docker.
function Start-Process {
    param($FilePath, $ArgumentList)
    $fake = [pscustomobject]@{ HasExited = $true; ExitCode = $script:unityExitCode }
    $fake | Add-Member -MemberType ScriptMethod -Name Refresh -Value { }
    $fake | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value { $true }
    foreach ($flag in '-testResults','-logFile','--lifecycle-report') {
        $file = $ArgumentList[$ArgumentList.IndexOf($flag) + 1].Trim('"')
        if ($flag -ne '--lifecycle-report' -or $script:emitLifecycle) {
            Set-Content -LiteralPath $file -Value $script:stageContent
        }
    }
    return $fake
}
function Get-RemainingSeconds { return 2 }

$clientRoot = $repoRoot
$TestFilter = 'test'
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('agar-script-contract-' + [guid]::NewGuid().ToString('N'))
$topologyReady = Join-Path $tempRoot 'ready'
$topologyRelease = Join-Path $tempRoot 'release'
$artifactRoot = $tempRoot
$topologyLog = Join-Path $tempRoot 'topology.jsonl'
$unityResultValidator = { param($ResultsPath,$TargetTestName)
    if ((Get-Content -LiteralPath $ResultsPath) -ne $TargetTestName) { throw 'Wrong phase results.' }
}
try {
    foreach ($script:unityExitCode in @(1, 0)) {
        $artifactRoot = Join-Path $tempRoot "early-$unityExitCode"
        $failure = $null
        try {
            Run-UnityPlayModeTest -UnityExecutable 'fake-unity' -Timeout 2 -DuringTraffic {
                throw 'Topology changes must not run after Unity exits.'
            }
        } catch { $failure = $_.Exception.Message }
        if ($failure -notlike "Unity exited with code $script:unityExitCode before live game traffic was ready.*") {
            throw "Expected immediate Unity exit failure. Got $failure"
        }
    }
    $artifactRoot = $tempRoot
    $script:stageContent = 'settlement'
    $script:emitLifecycle = $true
    Run-UnityPlayModeTest fake-unity 2 -TargetTest settlement
    Write-TopologyEvent before-crash data-1 old
    Write-TopologyEvent after-crash data-1 new
    $script:stageContent = 'smoke'
    $script:emitLifecycle = $false
    Run-UnityPlayModeTest fake-unity 2 -TargetTest smoke -Phase recovery
    foreach ($file in 'TestResults.xml','unity-editor.log','lifecycle-report.json') {
        if ((Get-Content -LiteralPath "$tempRoot/initial/$file") -ne 'settlement') { throw "Lost initial $file." }
    }
    if ((Test-Path -LiteralPath "$tempRoot/recovery/lifecycle-report.json") -or
        (Get-Content -LiteralPath "$tempRoot/recovery/unity-editor.log") -ne 'smoke' -or
        ((Get-Content -LiteralPath $topologyLog | ConvertFrom-Json).incarnation -join ',') -ne 'old,new') {
        throw 'Incorrect recovery evidence.'
    }
} finally {
    if ((Split-Path $tempRoot -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Test-Path -LiteralPath $tempRoot)) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}

# Exercise port ownership through structured Docker inspection, including IPv6
# duplicate bindings and mixed protocols, without modifying real containers.
function docker {
    $global:LASTEXITCODE = $script:dockerExitCode
    if ($args[0] -eq 'ps') {
        if ($script:containers.Count -gt 0) { 'test-container-id' }
    }
    elseif ($args[0] -eq 'inspect') {
        ConvertTo-Json -InputObject @($script:containers) -Depth 12
    }
    else { throw 'Unexpected Docker command in port test.' }
}
$assertLoopbackPort = {
    param([int]$Port, [string]$Protocol)
    if (($Protocol -eq 'tcp' -and $Port -eq $script:busyTcpPort) -or
        ($Protocol -eq 'udp' -and $Port -eq $script:busyUdpPort)) {
        throw "Cannot bind 127.0.0.1:$Port/$Protocol exclusively."
    }
}
function Assert-PortFailure {
    param([string]$Expected, [switch]$AllowTargetProject)
    $message = ''
    try { Assert-RequiredPortsAvailable -AllowTargetProject:$AllowTargetProject }
    catch { $message = $_.Exception.Message }
    if ($message -notlike $Expected) { throw "Expected '$Expected', got '$message'." }
}
$ProjectName = 'target-project'
$script:dockerExitCode = 0
$script:containers = @()
$script:busyTcpPort = 0
$script:busyUdpPort = 0
Assert-RequiredPortsAvailable
Assert-RequiredPortsAvailable -AllowTargetProject

$script:containers = @([pscustomobject]@{
    Name = '/retained-gateway'
    Config = @{ Labels = @{ 'com.docker.compose.project' = $ProjectName; 'com.docker.compose.service' = 'gateway-1' } }
    NetworkSettings = @{ Ports = @{ '20000/tcp' = @(
        @{ HostIp = '0.0.0.0'; HostPort = '20000' }
        @{ HostIp = '::'; HostPort = '20000' }
    ) } }
})
$script:busyTcpPort = 20000
Assert-RequiredPortsAvailable -AllowTargetProject
Assert-PortFailure '*20000/tcp*conflicts with a published port*'
$script:containers[0].Config.Labels['com.docker.compose.project'] = 'another-project'
Assert-PortFailure '*conflicts with a published port*' -AllowTargetProject
$script:containers[0].Config.Labels['com.docker.compose.project'] = $ProjectName
$script:containers[0].Config.Labels['com.docker.compose.service'] = 'battle-1'
Assert-PortFailure '*conflicts with a published port*' -AllowTargetProject
$script:containers[0].Config.Labels['com.docker.compose.service'] = 'gateway-1'
$script:containers[0].NetworkSettings.Ports = @{ '12345/tcp' = @(@{ HostIp = '127.0.0.1'; HostPort = '20000' }) }
Assert-PortFailure '*conflicts with a published port*' -AllowTargetProject
# A UDP mapping must never authorize a TCP listener using the same port number.
$script:containers[0].NetworkSettings.Ports = @{ '20000/udp' = @(@{ HostPort = '20000' }) }
Assert-PortFailure '*20000/tcp*exclusively*' -AllowTargetProject
$script:containers = @()
$script:busyTcpPort = 0
$script:busyUdpPort = 20001
Assert-PortFailure '*20001/udp*exclusively*' -AllowTargetProject
$script:dockerExitCode = 1
Assert-PortFailure '*Could not inspect running Docker containers*' -AllowTargetProject

# A separate process must fail immediately while the lock is held, then
# acquire it successfully after release, independent of Compose project name.
$lockDefinition = $ast.Find({ param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Enter-TestRunLock'
}, $true).Extent.Text
$lockName = 'Lakona.AgarThreeNodeE2E.Tests.' + [guid]::NewGuid().ToString('N')
$lock = Enter-TestRunLock -Name $lockName
try {
    $childCode = $lockDefinition + "`n`$lockName = '$lockName'" + @'

try { $lock = Enter-TestRunLock -Name $lockName; $lock.ReleaseMutex(); $lock.Dispose(); exit 1 }
catch { if ($_.Exception.Message -like 'Another Agar three-node test is running.*') { exit 0 }; throw }
'@
    & pwsh -NoProfile -EncodedCommand ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childCode)))
    if ($LASTEXITCODE -ne 0) { throw 'Concurrent run was not rejected.' }
}
finally { $lock.ReleaseMutex(); $lock.Dispose() }
$childCode = $lockDefinition + "`n`$lock = Enter-TestRunLock -Name '$lockName'; `$lock.ReleaseMutex(); `$lock.Dispose()"
& pwsh -NoProfile -EncodedCommand ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($childCode)))
if ($LASTEXITCODE -ne 0) { throw 'Run lock was not released.' }

# Exercise the actual startup orchestration with a retained target environment.
# Stop at Compose startup so these cases never launch containers or Unity.
$mainTry = $ast.EndBlock.Statements | Where-Object {
    $_ -is [System.Management.Automation.Language.TryStatementAst] -and
    $_.Body.Extent.Text.Contains('Write-Banner "Preflight"')
} | Select-Object -First 1
if ($null -eq $mainTry) { throw 'Could not locate startup orchestration.' }
$startupStatements = @()
foreach ($statement in $mainTry.Body.Statements) {
    $startupStatements += $statement.Extent.Text
    if ($statement.Extent.Text.StartsWith('Invoke-ComposeStartup ')) { break }
}
function Write-OverrideComposeFile { }
function Copy-AgarClient { return $repoRoot }
function Write-Banner { }
function Resolve-UnityExecutable { return 'fake-unity' }
function Test-Command { return $true }
function docker {
    $global:LASTEXITCODE = 0
    if ($args -contains 'down') { throw 'Startup cannot remove existing resources.' }
    if ($args[0] -eq 'volume' -and $script:retainedVolume) { 'existing-volume' }
    if ($args[0] -eq 'ps' -and $script:targetRunning) {
        foreach ($service in 'postgres','redis','data-1','gateway-1','battle-1') {
            "lakona-agar-three-node-test-$service"
        }
    }
}
function Assert-RequiredPortsAvailable {
    param([switch]$AllowTargetProject)
    $script:startupEvents.Add("ports:$([bool]$AllowTargetProject)")
    if ($script:foreignPortOccupied -or ($script:targetRunning -and -not $AllowTargetProject)) {
        throw 'Port conflict.'
    }
}
function Invoke-ComposeStartup { $script:startupEvents.Add('up'); throw 'startup-observed' }
$artifactRoot = $tempRoot
$composeFile = $target
$UnityPath = 'fake-unity'
$TimeoutSeconds = 600
$SkipBuild = $true
try {
    foreach ($case in @(
        @{ Expected = 'ports:False,up'; Error = 'startup-observed' }
        @{ Running = $true; Reuse = $true; Expected = 'ports:True,up'; Error = 'startup-observed' }
        @{ Running = $true; Expected = ''; Error = 'Project * already has resources.*' }
        @{ Volume = $true; Expected = ''; Error = 'Project * already has resources.*' }
        @{ Reuse = $true; Expected = ''; Error = 'Refusing to reuse *' }
        @{ Foreign = $true; Expected = 'ports:False'; Error = 'Port conflict.' }
    )) {
        $ReuseEnvironment = [bool]$case.Reuse
        $script:foreignPortOccupied = $case.Foreign
        $script:targetRunning = $case.Running
        $script:retainedVolume = $case.Volume
        $script:startupEvents = [Collections.Generic.List[string]]::new()
        $failure = ''
        try { Invoke-Expression ($startupStatements -join "`n") }
        catch { $failure = $_.Exception.Message }
        if ($failure -notlike $case.Error -or ($script:startupEvents -join ',') -ne $case.Expected) {
            throw "Unexpected startup behavior: $failure; $($script:startupEvents -join ',')"
        }
    }
}
finally { Remove-Item -LiteralPath $tempRoot -Force }
Write-Host 'Agar three-node script contract: PASS'
