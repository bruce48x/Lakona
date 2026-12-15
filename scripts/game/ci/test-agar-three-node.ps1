#Requires -Version 7.0
<#
.SYNOPSIS
    Local-only three-node smoke test for samples/Game.Unity.Agar.

.DESCRIPTION
    Starts the real Docker Compose topology for data-1, gateway-1, battle-1,
    Postgres, and Redis, then runs the existing Unity client PlayMode smoke
    test in batchmode. This script is intentionally local-only and is not a
    default cloud CI gate.

.EXAMPLE
    pwsh -NoProfile -File scripts/game/ci/test-agar-three-node.ps1

.EXAMPLE
    pwsh -NoProfile -File scripts/game/ci/test-agar-three-node.ps1 -UnityPath "$env:ProgramFiles\Unity\Hub\Editor\2022.3.62f1\Editor\Unity.exe" -KeepEnvironment

.EXAMPLE
    pwsh -NoProfile -File scripts/game/ci/test-agar-three-node.ps1 -TestFilter "SampleClient.Gameplay.Tests.DotArenaTwentyClientLifecyclePlayModeTests.TwentyClientsCompleteMatchBattleSettlementAndLeaderboard" -TimeoutSeconds 600
#>

[CmdletBinding()]
param(
    [string]$UnityPath = "",
    [string]$ProjectName = "lakona-agar-three-node-test",
    [int]$TimeoutSeconds = 600,
    [string]$TestFilter = "SampleClient.Gameplay.Tests.DotArenaThreeNodePlayModeTests.UnityClientCompletesThreeNodeMultiplayerSmoke",
    [switch]$KeepEnvironment,
    [switch]$ReuseEnvironment,
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = (Resolve-Path (Join-Path $scriptRoot "../../..")).Path
$sampleRoot = Join-Path $repoRoot "samples/Game.Unity.Agar"
$clientRoot = Join-Path $sampleRoot "Client"
$composeFile = Join-Path $sampleRoot "docker-compose.yml"
$artifactRoot = Join-Path $repoRoot ".tmp/agar-three-node/$([IO.Path]::GetRandomFileName())"
$topologyLog = Join-Path $artifactRoot 'topology.jsonl'
$unityWorkspace = Join-Path $artifactRoot 'workspace'
$overrideFile = Join-Path $artifactRoot "docker-compose.local-test.override.yml"
$unityLog = $null
$composeLog = Join-Path $artifactRoot "docker-compose.log"
$composeStartupLog = Join-Path $artifactRoot "docker-compose-startup.log"
$composeJson = Join-Path $artifactRoot "docker-compose.ps.json"
$topologyReady = Join-Path $artifactRoot "topology-traffic.ready"
$topologyRelease = Join-Path $artifactRoot "topology-traffic.release"
$unityResultValidator = Join-Path $scriptRoot "assert-unity-test-results.ps1"
$assertLoopbackPort = Join-Path $scriptRoot "assert-agar-loopback-port.ps1"
$defaultSmokeTest = "SampleClient.Gameplay.Tests.DotArenaThreeNodePlayModeTests.UnityClientCompletesThreeNodeMultiplayerSmoke"
$deadline = $null

function Write-Banner {
    param([string]$Text)
    $line = "=" * 72
    Write-Host ""
    Write-Host $line -ForegroundColor Cyan
    Write-Host "  $Text" -ForegroundColor Cyan
    Write-Host $line -ForegroundColor Cyan
}

function Invoke-Compose {
    param([string[]]$Arguments)
    & docker compose -p $ProjectName -f $composeFile -f $overrideFile @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "docker compose $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Invoke-ComposeStartup {
    param(
        [string[]]$Arguments,
        [int]$Timeout
    )

    if ($Timeout -le 0) {
        throw "docker compose up timed out after 0 seconds."
    }

    $startInfo = [System.Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = "docker"
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true

    foreach ($argument in @("compose", "-p", $ProjectName, "-f", $composeFile, "-f", $overrideFile) + $Arguments) {
        [void]$startInfo.ArgumentList.Add($argument)
    }

    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    $commandLine = "docker " + (($startInfo.ArgumentList | ForEach-Object { $_ }) -join " ")
    $timedOut = $false
    $exitCode = $null
    $stdout = ""
    $stderr = ""

    try {
        [void]$process.Start()
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()

        $timeoutMilliseconds = [Math]::Min(([int64]$Timeout * 1000), [int64][int]::MaxValue)
        if (-not $process.WaitForExit([int]$timeoutMilliseconds)) {
            $timedOut = $true
            try {
                $process.Kill($true)
            }
            catch {
                try {
                    $process.Kill()
                }
                catch {
                    Write-Host "  Could not kill docker compose startup process: $($_.Exception.Message)" -ForegroundColor DarkYellow
                }
            }

            $process.WaitForExit()
        }
        else {
            $process.WaitForExit()
            $exitCode = $process.ExitCode
        }

        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
    }
    finally {
        $process.Dispose()
    }

    @(
        "Command: $commandLine"
        "Timed out: $timedOut"
        "Exit code: $exitCode"
        ""
        "STDOUT:"
        $stdout
        ""
        "STDERR:"
        $stderr
    ) | Set-Content -LiteralPath $composeStartupLog -Encoding UTF8

    if ($timedOut) {
        throw "docker compose up timed out after $Timeout seconds. Startup log: $composeStartupLog"
    }

    if ($exitCode -ne 0) {
        throw "docker compose $($Arguments -join ' ') failed with exit code $exitCode. Startup log: $composeStartupLog"
    }
}

function Test-Command {
    param([string]$Command)
    $existing = Get-Command $Command -ErrorAction SilentlyContinue
    return $null -ne $existing
}

function Get-UnityProjectEditorVersion {
    $projectVersionFile = Join-Path $clientRoot "ProjectSettings\ProjectVersion.txt"
    if (-not (Test-Path -LiteralPath $projectVersionFile)) {
        return ""
    }

    foreach ($line in Get-Content -LiteralPath $projectVersionFile -ErrorAction SilentlyContinue) {
        if ($line -match '^\s*m_EditorVersion:\s*(?<Version>\S+)\s*$') {
            return $Matches["Version"]
        }
    }

    return ""
}

function Get-UnityVersionSortKey {
    param([string]$Version)

    if ($Version -match '^(?<Major>\d+)\.(?<Minor>\d+)\.(?<Patch>\d+)') {
        return "{0:D6}.{1:D6}.{2:D6}.{3}" -f [int]$Matches["Major"], [int]$Matches["Minor"], [int]$Matches["Patch"], $Version
    }

    return "000000.000000.000000.$Version"
}

function Add-UnityCandidate {
    param(
        [System.Collections.Generic.List[string]]$Candidates,
        [string]$Path
    )

    if (-not [string]::IsNullOrWhiteSpace($Path)) {
        $Candidates.Add($Path)
    }
}

function Resolve-UnityExecutable {
    param([string]$ExplicitPath)

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path -LiteralPath $ExplicitPath)) {
            throw "Unity executable was not found. Pass -UnityPath or set UNITY_PATH."
        }

        Add-UnityCandidate $candidates $ExplicitPath
    }

    Add-UnityCandidate $candidates $env:UNITY_PATH

    $programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    if (-not [string]::IsNullOrWhiteSpace($programFiles)) {
        $hubRoot = Join-Path $programFiles "Unity\Hub\Editor"
        $projectEditorVersion = Get-UnityProjectEditorVersion
        if (-not [string]::IsNullOrWhiteSpace($projectEditorVersion)) {
            Add-UnityCandidate $candidates (Join-Path $hubRoot "$projectEditorVersion\Editor\Unity.exe")
        }

        if (Test-Path $hubRoot) {
            Get-ChildItem -LiteralPath $hubRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -like "2022.3.*" } |
                Sort-Object @{ Expression = { Get-UnityVersionSortKey $_.Name }; Descending = $true } |
                ForEach-Object {
                    Add-UnityCandidate $candidates (Join-Path $_.FullName "Editor\Unity.exe")
                }

            Get-ChildItem -LiteralPath $hubRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -notlike "2022.3.*" } |
                Sort-Object @{ Expression = { Get-UnityVersionSortKey $_.Name }; Descending = $true } |
                ForEach-Object {
                    Add-UnityCandidate $candidates (Join-Path $_.FullName "Editor\Unity.exe")
                }
        }

        Add-UnityCandidate $candidates (Join-Path $programFiles "Unity\Editor\Unity.exe")
    }

    foreach ($candidate in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path -LiteralPath $candidate)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    throw "Unity executable was not found. Pass -UnityPath or set UNITY_PATH."
}

function Copy-AgarClient {
    # Unity rewrites package locks and platform settings even in batch mode.
    # Preserve the relative UPM paths without importing the user's Library.
    $copy = Join-Path $unityWorkspace 'Agar'
    $client = Join-Path $copy 'Client'
    New-Item -ItemType Directory -Path $client, "$copy/Shared", "$unityWorkspace/Common" | Out-Null
    Copy-Item -LiteralPath "$repoRoot/samples/Common/UnityEditor" -Destination "$unityWorkspace/Common" -Recurse
    Get-ChildItem -LiteralPath "$sampleRoot/Shared" -Force |
        Where-Object Name -NotIn 'bin','obj' |
        Copy-Item -Destination "$copy/Shared" -Recurse
    foreach ($folder in 'Assets','Packages','ProjectSettings') {
        Copy-Item -LiteralPath "$sampleRoot/Client/$folder" -Destination $client -Recurse
    }
    return $client
}

function Write-OverrideComposeFile {
    New-Item -ItemType Directory -Force -Path $artifactRoot | Out-Null
    @"
services:
  data-1:
    container_name: lakona-agar-three-node-test-data-1
    ports: !override
      - "127.0.0.1:20081:20080"
      - "127.0.0.1:21000:21000"
    environment:
      Lakona__Health__ClusterDiagnosticsEnabled: "true"
      Lakona__Cluster__Endpoint: tcp://10.10.0.1:21001
    networks:
      agar-cluster:
        ipv4_address: 10.10.0.1
  gateway-1:
    container_name: lakona-agar-three-node-test-gateway-1
    ports: !override
      - "127.0.0.1:20000:20000"
      - "127.0.0.1:20080:20080"
    environment:
      Lakona__Health__ClusterDiagnosticsEnabled: "true"
      Lakona__Endpoints: >-
        [
          {
            "Transport": "websocket",
            "Serializer": "memorypack",
            "Host": "0.0.0.0",
            "AdvertisedHost": "127.0.0.1",
            "Port": 20000,
            "Path": "/ws",
            "ReliablePush": true,
            "RpcServices": [ "login", "player" ]
          }
        ]
      Lakona__Cluster__Endpoint: tcp://10.10.0.2:21002
    networks:
      agar-cluster:
        ipv4_address: 10.10.0.2
  battle-1:
    container_name: lakona-agar-three-node-test-battle-1
    ports: !override
      - "127.0.0.1:20001:20001/udp"
      - "127.0.0.1:20082:20080"
    environment:
      Lakona__Health__ClusterDiagnosticsEnabled: "true"
      Lakona__Endpoints: >-
        [
          {
            "Transport": "kcp",
            "Serializer": "memorypack",
            "Host": "0.0.0.0",
            "AdvertisedHost": "127.0.0.1",
            "Port": 20001,
            "ReliablePush": false,
            "RpcServices": [ "battle" ]
          }
        ]
      Lakona__Cluster__Endpoint: tcp://10.10.0.3:21003
    networks:
      agar-cluster:
        ipv4_address: 10.10.0.3
  postgres:
    container_name: lakona-agar-three-node-test-postgres
    ports: !override
      - "127.0.0.1:25432:5432"
  redis:
    container_name: lakona-agar-three-node-test-redis
    ports: !override
      - "127.0.0.1:26379:6379"
networks:
  agar-cluster:
    ipam:
      config:
        - subnet: 10.10.0.0/24
          gateway: 10.10.0.254
          ip_range: 10.10.0.128/25
"@ | Set-Content -LiteralPath $overrideFile -Encoding UTF8
}

function Wait-Until {
    param(
        [string]$Description,
        [scriptblock]$Predicate,
        [int]$Timeout
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($Timeout)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        if (& $Predicate) {
            Write-Host "  OK: $Description" -ForegroundColor Green
            return
        }

        Start-Sleep -Seconds 2
    }

    throw "Timed out waiting for $Description."
}

function Get-RemainingSeconds {
    if ($null -eq $script:deadline) {
        throw "Timeout deadline has not been initialized."
    }

    $remaining = [int][Math]::Floor(($script:deadline - [DateTimeOffset]::UtcNow).TotalSeconds)
    if ($remaining -le 0) {
        throw "Timed out after $TimeoutSeconds seconds."
    }

    return $remaining
}

function Get-ContainerId {
    param([string]$Service)
    $id = & docker compose -p $ProjectName -f $composeFile -f $overrideFile ps -q $Service
    if ($LASTEXITCODE -ne 0) {
        return ""
    }

    return ($id | Select-Object -First 1)
}

function Test-ServiceRunning {
    param([string]$Service)
    $id = Get-ContainerId $Service
    if ([string]::IsNullOrWhiteSpace($id)) {
        return $false
    }

    $state = & docker inspect --format "{{.State.Status}}" $id 2>$null
    return $LASTEXITCODE -eq 0 -and $state -eq "running"
}

function Test-ServiceHealthy {
    param([string]$Service)
    $id = Get-ContainerId $Service
    if ([string]::IsNullOrWhiteSpace($id)) {
        return $false
    }

    $health = & docker inspect --format "{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}" $id 2>$null
    return $LASTEXITCODE -eq 0 -and ($health -eq "healthy" -or $health -eq "running")
}

function Test-TcpPort {
    param(
        [string]$HostName,
        [int]$Port
    )

    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        $task = $client.ConnectAsync($HostName, $Port)
        if (-not $task.Wait(1000)) {
            return $false
        }

        return $client.Connected
    }
    catch {
        return $false
    }
    finally {
        $client.Dispose()
    }
}

function Get-DockerPublishedPorts {
    $ids = @(& docker ps -q)
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect running Docker containers.' }
    if ($ids.Count -eq 0) { return }
    $json = & docker inspect @ids
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect Docker port ownership.' }
    foreach ($container in ($json -join "`n" | ConvertFrom-Json)) {
        foreach ($port in $container.NetworkSettings.Ports.PSObject.Properties) {
            $parts = $port.Name -split '/'
            foreach ($binding in $port.Value) {
                [pscustomobject]@{
                    Port = [int]$binding.HostPort
                    Protocol = $parts[1]
                    ContainerPort = [int]$parts[0]
                    HostAddress = $binding.HostIp
                    Name = $container.Name
                    Project = $container.Config.Labels.'com.docker.compose.project'
                    Service = $container.Config.Labels.'com.docker.compose.service'
                }
            }
        }
    }
}

function Assert-RequiredPortsAvailable {
    param([switch]$AllowTargetProject)

    $published = @(Get-DockerPublishedPorts)
    $required = @(
        @{ Port = 20000; Protocol = 'tcp'; Service = 'gateway-1'; ContainerPort = 20000 }
        @{ Port = 20001; Protocol = 'udp'; Service = 'battle-1'; ContainerPort = 20001 }
        @{ Port = 20080; Protocol = 'tcp'; Service = 'gateway-1'; ContainerPort = 20080 }
        @{ Port = 20081; Protocol = 'tcp'; Service = 'data-1'; ContainerPort = 20080 }
        @{ Port = 20082; Protocol = 'tcp'; Service = 'battle-1'; ContainerPort = 20080 }
        @{ Port = 21000; Protocol = 'tcp'; Service = 'data-1'; ContainerPort = 21000 }
        @{ Port = 25432; Protocol = 'tcp'; Service = 'postgres'; ContainerPort = 5432 }
        @{ Port = 26379; Protocol = 'tcp'; Service = 'redis'; ContainerPort = 6379 }
    )
    foreach ($port in $required) {
        $owners = @($published | Where-Object {
            $_.Port -eq $port.Port -and $_.Protocol -eq $port.Protocol -and
                ($_.HostAddress -in @('127.0.0.1', '0.0.0.0', '') -or
                    ($ReuseEnvironment -and $_.Project -ceq $ProjectName -and $_.Service -ceq $port.Service))
        })
        if ($owners.Count -gt 0) {
            foreach ($owner in $owners) {
                if (-not $AllowTargetProject -or $owner.Project -cne $ProjectName -or
                    $owner.Service -cne $port.Service -or $owner.ContainerPort -ne $port.ContainerPort) {
                    throw "127.0.0.1:$($port.Port)/$($port.Protocol) conflicts with a published port of '$($owner.Name)'."
                }
                if ($ReuseEnvironment -and $owner.HostAddress -ne '127.0.0.1') {
                    throw "Cannot reuse '$($owner.Name)': expected 127.0.0.1:$($port.Port)/$($port.Protocol), found '$($owner.HostAddress)'."
                }
            }
            continue
        }
        & $assertLoopbackPort -Port $port.Port -Protocol $port.Protocol
    }
}

function Assert-TestProject {
    $label = "label=com.docker.compose.project=$ProjectName"
    $names = @(& docker ps -a --filter $label --format '{{.Names}}')
    if ($LASTEXITCODE) { throw 'Could not check Compose containers.' }
    if ($ReuseEnvironment) {
        $expected = @('postgres','redis','data-1','gateway-1','battle-1') |
            ForEach-Object { "lakona-agar-three-node-test-$_" }
        if (!$names.Count -or (Compare-Object $expected $names -CaseSensitive)) {
            throw "Refusing to reuse '$ProjectName'. Expected the five Agar test containers."
        }
        return
    }

    $volumes = @(& docker volume ls --filter $label -q)
    if ($LASTEXITCODE) { throw 'Could not check Compose volumes.' }
    $networks = @(& docker network ls --filter $label -q)
    if ($LASTEXITCODE) { throw 'Could not check Compose networks.' }
    if ($names.Count -or $volumes.Count -or $networks.Count) {
        throw "Project '$ProjectName' already has resources. Use a fresh test project or explicitly reuse a dedicated test environment."
    }
}

function Enter-TestRunLock {
    param([string]$Name = $(if ($IsWindows) { 'Global\Lakona.AgarThreeNodeE2E' } else { 'Lakona.AgarThreeNodeE2E' }))
    $mutex = [Threading.Mutex]::new($false, $Name)
    try {
        try { $acquired = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (-not $acquired) { throw 'Another Agar three-node test is running. Run tests serially, even with different -ProjectName values.' }
        return $mutex
    }
    catch {
        $mutex.Dispose()
        throw
    }
}

function Run-RedisMembershipContractTest {
    $password = if ([string]::IsNullOrWhiteSpace($env:REDIS_PASSWORD)) { "lakona-game_redis_dev_password" } else { $env:REDIS_PASSWORD }
    $previous = $env:LAKONA_TEST_REDIS_CONNECTION
    try {
        $env:LAKONA_TEST_REDIS_CONNECTION = "127.0.0.1:26379,password=$password"
        & dotnet test "tests/Lakona.Game.Cluster.Tests/Lakona.Game.Cluster.Tests.csproj" `
            --filter "Category=RedisIntegration" `
            --verbosity minimal
        if ($LASTEXITCODE -ne 0) {
            throw "Redis Membership Table contract test failed."
        }
    }
    finally {
        $env:LAKONA_TEST_REDIS_CONNECTION = $previous
    }
}

function Test-ReadinessEndpoint {
    param([int]$Port)

    try {
        $response = Invoke-WebRequest `
            -Uri "http://127.0.0.1:$Port/_lakona/health/ready" `
            -Method Get `
            -TimeoutSec 2 `
            -UseBasicParsing
        return $response.StatusCode -eq 200
    }
    catch {
        return $false
    }
}

function Save-ComposeArtifacts {
    try {
        $composeStatus = & docker compose -p $ProjectName -f $composeFile -f $overrideFile ps --format json 2>&1
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0) {
            $composeStatus | Set-Content -LiteralPath $composeJson -Encoding UTF8
        }
        else {
            @(
                "WARNING: docker compose ps --format json failed with exit code $exitCode."
                "Command output:"
                $composeStatus
            ) | Set-Content -LiteralPath $composeJson -Encoding UTF8
        }
    }
    catch {
        Write-Host "  Could not write compose status JSON: $($_.Exception.Message)" -ForegroundColor DarkYellow
    }

    try {
        $composeLogs = & docker compose -p $ProjectName -f $composeFile -f $overrideFile logs --no-color 2>&1
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0) {
            $composeLogs | Set-Content -LiteralPath $composeLog -Encoding UTF8
        }
        else {
            @(
                "WARNING: docker compose logs --no-color failed with exit code $exitCode."
                "Command output:"
                $composeLogs
            ) | Set-Content -LiteralPath $composeLog -Encoding UTF8
        }
    }
    catch {
        Write-Host "  Could not write compose logs: $($_.Exception.Message)" -ForegroundColor DarkYellow
    }
}

function Show-LogTail {
    param(
        [string]$Path,
        [string]$Label
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    Write-Host ""
    Write-Host "$Label tail:" -ForegroundColor Yellow
    Get-Content -LiteralPath $Path -Tail 120
}

function Assert-NoMembershipProbeHandlerError {
    $composeContent = Get-Content -LiteralPath $composeLog -Raw
    $occurrences = ([regex]::Matches(
        $composeContent,
        'status HandlerError service 1431061249 method (16|17)'
    )).Count
    if ($occurrences -ne 0) {
        throw "Membership probe/gossip HandlerError observed $occurrences time(s) in $composeLog."
    }
}

function Assert-NoStaleActorRegistryViewError {
    $composeContent = Get-Content -LiteralPath $composeLog -Raw
    $occurrences = ([regex]::Matches(
        $composeContent,
        'Actor registry has not observed the requested Membership view'
    )).Count
    if ($occurrences -ne 0) {
        throw "Stale Actor registry Membership view error observed $occurrences time(s) in $composeLog."
    }
}

function Get-ClusterSnapshot {
    param([int]$Port)

    return Invoke-RestMethod `
        -Uri "http://127.0.0.1:$Port/_lakona/health/cluster" `
        -Method Get `
        -TimeoutSec 2
}

function Get-ActiveNodeIncarnation {
    param(
        [ValidatePattern('^[A-Za-z0-9-]+$')]
        [string]$NodeId
    )

    $password = if ([string]::IsNullOrWhiteSpace($env:REDIS_PASSWORD)) { "lakona-game_redis_dev_password" } else { $env:REDIS_PASSWORD }
    $query = @'
local fields = redis.call('HKEYS', KEYS[1])
for _, field in ipairs(fields) do
  if string.sub(field, 1, 2) == 'p|' and redis.call('HGET', KEYS[1], 's|' .. string.sub(field, 3)) == '1' then
    local member = cjson.decode(redis.call('HGET', KEYS[1], field))
    if member.nodeId == ARGV[1] then return member.incarnation end
  end
end
return ''
'@
    $result = & docker compose -p $ProjectName -f $composeFile -f $overrideFile `
        exec -T -e "REDISCLI_AUTH=$password" redis redis-cli --raw `
        EVAL $query 1 "lakona:{membership}:table" $NodeId
    if ($LASTEXITCODE -ne 0) {
        throw "Could not query the Active membership incarnation for $NodeId."
    }

    $values = @($result | ForEach-Object { $_.Trim() } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($values.Count -ne 1) {
        throw "Expected one Active membership incarnation for $NodeId; found $($values.Count)."
    }

    return $values[0]
}

function Test-SharedActiveClusterView {
    try {
        $snapshots = @(20081, 20080, 20082 | ForEach-Object { Get-ClusterSnapshot $_ })
        $identity = $snapshots | ForEach-Object { "$($_.cluster):$($_.view)" } | Select-Object -Unique
        if ($identity.Count -ne 1) {
            return $false
        }

        return $snapshots | ForEach-Object {
            @($_.members).Count -eq 3 -and @($_.members | Where-Object { $_.state -ne 'active' }).Count -eq 0
        } | Where-Object { -not $_ } | Measure-Object | Select-Object -ExpandProperty Count | ForEach-Object { $_ -eq 0 }
    }
    catch {
        return $false
    }
}

function Write-TopologyEvent([string]$Phase, [string]$Node, [string]$Incarnation) {
    [ordered]@{
        time = [DateTimeOffset]::UtcNow.ToString('o')
        phase = $Phase
        node = $Node
        incarnation = $Incarnation
    } | ConvertTo-Json -Compress | Add-Content -LiteralPath $topologyLog
}

function Run-UnityPlayModeTest {
    param(
        [string]$UnityExecutable,
        [int]$Timeout,
        [scriptblock]$DuringTraffic = $null,
        [string]$TargetTest = $TestFilter,
        [ValidateSet('initial','recovery')][string]$Phase = 'initial'
    )

    $stage = (New-Item -ItemType Directory -Path (Join-Path $artifactRoot $Phase)).FullName
    $testResults = Join-Path $stage 'TestResults.xml'
    $script:unityLog = Join-Path $stage 'unity-editor.log'
    $lifecycleReport = Join-Path $stage 'lifecycle-report.json'
    $unityArgs = @(
        "-batchmode",
        "-projectPath", $clientRoot,
        "-runTests",
        "-testPlatform", "PlayMode",
        "-testFilter", $TargetTest,
        "-testResults", $testResults,
        "-logFile", $unityLog,
        "--host", "127.0.0.1",
        "--port", "20000",
        "--path", "/ws",
        "--lifecycle-report", $lifecycleReport
    )
    if ($null -ne $DuringTraffic) {
        $unityArgs += @(
            "--topology-ready", $topologyReady,
            "--topology-release", $topologyRelease
        )
    }

    Write-Host "  Unity: $UnityExecutable"
    Write-Host "  Project: $clientRoot"
    Write-Host "  Test: $TargetTest"
    $launch = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{ NoNewWindow = $true } }
    $arguments = $unityArgs | ForEach-Object { if ($_ -match '\s') { '"'+$_+'"' } else { $_ } }
    $process = Start-Process -FilePath $UnityExecutable -ArgumentList $arguments -PassThru @launch
    try {
        if ($null -ne $DuringTraffic) {
            Wait-Until "Unity client is sending live game traffic" {
                $process.Refresh()
                if ($process.HasExited) {
                    throw "Unity exited with code $($process.ExitCode) before live game traffic was ready. See $unityLog and $testResults."
                }
                Test-Path -LiteralPath $topologyReady
            } (Get-RemainingSeconds)
            & $DuringTraffic
            "continue" | Set-Content -LiteralPath $topologyRelease -Encoding ASCII
        }

        $waitSeconds = [Math]::Min($Timeout, (Get-RemainingSeconds))
        if (!$process.WaitForExit($waitSeconds * 1000)) {
            throw "Unity PlayMode test timed out after $waitSeconds seconds."
        }
    } finally {
        if (!$process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit()
        }
    }
    if ($process.ExitCode -ne 0) {
        throw "Unity PlayMode test failed with exit code $($process.ExitCode)."
    }

    & $unityResultValidator -ResultsPath $testResults -TargetTestName $TargetTest
}

if ($TimeoutSeconds -lt 60) {
    throw "-TimeoutSeconds must be at least 60."
}

if ([string]::IsNullOrWhiteSpace($TestFilter)) {
    throw "-TestFilter must identify a Unity PlayMode test."
}

$unity = ""
$failed = $false
$composeStarted = $false
$runLock = Enter-TestRunLock

try {
    New-Item -ItemType Directory -Force -Path $artifactRoot | Out-Null
    Write-OverrideComposeFile
    Write-Banner "Preflight"
    $unity = Resolve-UnityExecutable $UnityPath
    Write-Host "  Unity executable: $unity" -ForegroundColor Green

    if (-not (Test-Command "docker")) {
        throw "docker compose is not available because docker was not found on PATH."
    }

    & docker compose version | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "docker compose is not available."
    }

    if (-not (Test-Path -LiteralPath $composeFile)) {
        throw "Compose file was not found: $composeFile"
    }

    if (-not (Test-Path -LiteralPath $clientRoot)) {
        throw "Unity client project was not found: $clientRoot"
    }

    Assert-TestProject
    Assert-RequiredPortsAvailable -AllowTargetProject:$ReuseEnvironment
    $clientRoot = Copy-AgarClient
    $script:deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)

    Write-Banner "Start Agar three-node topology"
    $upArgs = @("up", "-d")
    if (-not $SkipBuild) {
        $upArgs += "--build"
    }

    $composeStarted = $true
    Invoke-ComposeStartup $upArgs (Get-RemainingSeconds)

    Write-Banner "Wait for readiness"
    Wait-Until "Postgres healthy" { Test-ServiceHealthy "postgres" } (Get-RemainingSeconds)
    Wait-Until "Redis healthy" { Test-ServiceHealthy "redis" } (Get-RemainingSeconds)
    Write-Banner "Verify Redis Membership Table contract"
    Run-RedisMembershipContractTest
    Wait-Until "data-1 running" { Test-ServiceRunning "data-1" } (Get-RemainingSeconds)
    Wait-Until "gateway-1 running" { Test-ServiceRunning "gateway-1" } (Get-RemainingSeconds)
    Wait-Until "battle-1 running" { Test-ServiceRunning "battle-1" } (Get-RemainingSeconds)
    Wait-Until "data-1 ready" { Test-ReadinessEndpoint 20081 } (Get-RemainingSeconds)
    Wait-Until "gateway-1 ready" { Test-ReadinessEndpoint 20080 } (Get-RemainingSeconds)
    Wait-Until "battle-1 ready" { Test-ReadinessEndpoint 20082 } (Get-RemainingSeconds)
    Wait-Until "three nodes share one Active membership view" { Test-SharedActiveClusterView } (Get-RemainingSeconds)
    Wait-Until "gateway port 20000 reachable" { Test-TcpPort "127.0.0.1" 20000 } (Get-RemainingSeconds)

    $supportsTopologyChangeWindow = $TestFilter -eq $defaultSmokeTest
    if ($supportsTopologyChangeWindow) {
        Write-Banner "Run Unity traffic while restarting data node"
        $dataIncarnationBefore = Get-ActiveNodeIncarnation "data-1"
        Write-TopologyEvent 'before-live-restart' 'data-1' $dataIncarnationBefore
        Run-UnityPlayModeTest $unity (Get-RemainingSeconds) {
            Invoke-Compose @("restart", "data-1")
            Wait-Until "restarted data-1 ready during live traffic" { Test-ReadinessEndpoint 20081 } (Get-RemainingSeconds)
            Wait-Until "three nodes reconverge during live traffic" { Test-SharedActiveClusterView } (Get-RemainingSeconds)
        }
        $dataIncarnationAfter = Get-ActiveNodeIncarnation "data-1"
        Write-TopologyEvent 'after-live-restart' 'data-1' $dataIncarnationAfter
        if ($dataIncarnationBefore -eq $dataIncarnationAfter) {
            throw "data-1 restart reused its previous membership incarnation."
        }
        Write-Host "  OK: live traffic continued while data-1 rejoined with a new incarnation" -ForegroundColor Green
    }
    else {
        Write-Banner "Run requested Unity PlayMode test"
        Run-UnityPlayModeTest $unity (Get-RemainingSeconds)
    }

    Write-Banner "Verify exact-incarnation gateway restart"
    $gatewayIncarnationBefore = Get-ActiveNodeIncarnation "gateway-1"
    Write-TopologyEvent 'before-restart' 'gateway-1' $gatewayIncarnationBefore
    Invoke-Compose @("restart", "gateway-1")
    Wait-Until "restarted gateway-1 ready" { Test-ReadinessEndpoint 20080 } (Get-RemainingSeconds)
    Wait-Until "three nodes reconverge on one Active membership view" { Test-SharedActiveClusterView } (Get-RemainingSeconds)
    $gatewayIncarnationAfter = Get-ActiveNodeIncarnation "gateway-1"
    Write-TopologyEvent 'after-restart' 'gateway-1' $gatewayIncarnationAfter
    if ($gatewayIncarnationBefore -eq $gatewayIncarnationAfter) {
        throw "gateway-1 restart reused its previous membership incarnation."
    }
    Write-Host "  OK: gateway-1 was fenced and replaced with a new incarnation" -ForegroundColor Green

    Write-Banner "Verify whole-cluster crash recovery"
    $incarnationsBeforeCrash = @{
        "data-1" = Get-ActiveNodeIncarnation "data-1"
        "gateway-1" = Get-ActiveNodeIncarnation "gateway-1"
        "battle-1" = Get-ActiveNodeIncarnation "battle-1"
    }
    foreach ($nodeId in $incarnationsBeforeCrash.Keys) {
        Write-TopologyEvent 'before-crash' $nodeId $incarnationsBeforeCrash[$nodeId]
    }
    Invoke-Compose @("kill", "data-1", "gateway-1", "battle-1")
    Invoke-Compose @("up", "-d", "data-1", "gateway-1", "battle-1")
    Wait-Until "crash-recovered data-1 ready" { Test-ReadinessEndpoint 20081 } (Get-RemainingSeconds)
    Wait-Until "crash-recovered gateway-1 ready" { Test-ReadinessEndpoint 20080 } (Get-RemainingSeconds)
    Wait-Until "crash-recovered battle-1 ready" { Test-ReadinessEndpoint 20082 } (Get-RemainingSeconds)
    Wait-Until "crash-recovered nodes share one Active membership view" { Test-SharedActiveClusterView } (Get-RemainingSeconds)
    foreach ($nodeId in @("data-1", "gateway-1", "battle-1")) {
        $current = Get-ActiveNodeIncarnation $nodeId
        Write-TopologyEvent 'after-crash' $nodeId $current
        if ($incarnationsBeforeCrash[$nodeId] -eq $current) {
            throw "$nodeId reused its previous membership incarnation after a crash restart."
        }
    }
    Write-Host "  OK: all three crashed nodes rejoined with new incarnations" -ForegroundColor Green

    Write-Banner "Run Unity PlayMode smoke after whole-cluster recovery"
    Run-UnityPlayModeTest -UnityExecutable $unity -Timeout (Get-RemainingSeconds) -TargetTest $defaultSmokeTest -Phase recovery

    Write-Banner "Verify membership startup log"
    Save-ComposeArtifacts
    Assert-NoMembershipProbeHandlerError
    Assert-NoStaleActorRegistryViewError

}
catch {
    $failed = $true
    Write-Host ""
    Write-Host "Agar three-node local test failed: $($_.Exception.Message)" -ForegroundColor Red
    if ($composeStarted) {
        Save-ComposeArtifacts
        if ($unityLog) { Show-LogTail $unityLog "Unity editor log" }
        Show-LogTail $composeLog "Docker Compose log"
    }

    Write-Host ""
    Write-Host "Artifacts: $artifactRoot" -ForegroundColor Yellow
    throw
}
finally {
    try {
        if ($KeepEnvironment -or $ReuseEnvironment) {
            Write-Host "Preserving Docker Compose environment: project=$ProjectName" -ForegroundColor Yellow
        }
        elseif ($composeStarted) {
            Write-Banner "Cleanup"
            & docker compose -p $ProjectName -f $composeFile -f $overrideFile down --volumes
            if ($LASTEXITCODE -ne 0) {
                if (!$failed) { throw "Cleanup failed for $ProjectName. See $artifactRoot." }
                Write-Warning "Cleanup also failed for $ProjectName."
            }
        }
    }
    finally {
        try {
            $path = [IO.Path]::GetFullPath($unityWorkspace)
            if ((Split-Path $path -Parent) -eq $artifactRoot -and (Test-Path -LiteralPath $path)) {
                Remove-Item -LiteralPath $path -Recurse -Force
            }
        } finally {
            $runLock.ReleaseMutex()
            $runLock.Dispose()
        }
    }
}
Write-Banner "Agar three-node local test passed"
Write-Host "Artifacts: $artifactRoot" -ForegroundColor Green
