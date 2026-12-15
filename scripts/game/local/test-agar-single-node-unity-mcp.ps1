#Requires -Version 7.0
<#
.SYNOPSIS
    Prepare an isolated Agar server for an already open Unity MCP session.
.DESCRIPTION
    Use -Stop -SessionId <id> to clean up only this run. The default brings
    up single-1 with disposable Compose databases. -UseLocalPersistence builds
    and starts the sample app against the configured development databases.
#>
[CmdletBinding(DefaultParameterSetName='Start')]
param(
    [Parameter(ParameterSetName='Start')][switch]$UseLocalPersistence,
    [Parameter(ParameterSetName='Start')][switch]$Restore,
    [Parameter(ParameterSetName='Start')][ValidateRange(10,1800)][int]$TimeoutSeconds = 300,
    [Parameter(Mandatory,ParameterSetName='Stop')][switch]$Stop,
    [Parameter(Mandatory,ParameterSetName='Stop')][ValidatePattern('^[a-f0-9]{32}$')][string]$SessionId
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$sampleRoot = Join-Path $repoRoot 'samples/Game.Unity.Agar'
$appDir = Join-Path $sampleRoot 'Server/App'
$executable = Join-Path $appDir 'bin/Debug/net10.0/Server.App'
if ($IsWindows) { $executable += '.exe' }
if (!$Stop) { $SessionId = [guid]::NewGuid().ToString('N') }
$artifactRoot = Join-Path $repoRoot ".tmp/agar-single-node-unity-mcp/$SessionId"
$recordPath = Join-Path $artifactRoot 'server.json'
$project = "lakona-agar-mcp-$SessionId"
$override = Join-Path $artifactRoot 'compose.override.yml'
$composeArgs = @('compose', '-p', $project, '-f', (Join-Path $sampleRoot 'docker-compose.yml'),
    '-f', $override, '--profile', 'single')

function Assert-UnityMcpPrerequisites {
    if (!(Test-Path -LiteralPath (Join-Path $sampleRoot 'Client/Temp/UnityLockfile')) -or
        !(Get-Process -Name Unity -ErrorAction SilentlyContinue)) {
        throw 'Open samples/Game.Unity.Agar/Client in Unity and connect MCP for Unity.'
    }
    foreach ($port in 8180,8080) {
        $client = [Net.Sockets.TcpClient]::new()
        try {
            if ($client.ConnectAsync('127.0.0.1', $port).Wait(1000) -and $client.Connected) {
                Write-Host "TCP listener on $port. Confirm the Agar project through MCP."
                return
            }
        } catch [AggregateException] {
            continue
        } finally { $client.Dispose() }
    }
    throw 'No local MCP listener on 8180 or 8080.'
}

function Write-SessionCompose {
    # Keep the sample's services but isolate container names, data and ports.
    @"
services:
  single-1:
    container_name: $project-single
    ports: !override
      - "127.0.0.1:20000:20000"
      - "127.0.0.1:20001:20001/udp"
      - "127.0.0.1:20080:20080"
  postgres:
    container_name: $project-postgres
    ports: !reset []
  redis:
    container_name: $project-redis
    ports: !reset []
"@ | Set-Content -LiteralPath $override
}

function Stop-AgarSession {
    $record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json
    if ($record.session -cne $SessionId -or $record.checkout -cne $repoRoot) {
        throw "Session identity mismatch: $recordPath"
    }
    if ($record.kind -eq 'compose' -and $record.project -ceq $project) {
        try {
            & docker @composeArgs logs --no-color > (Join-Path $artifactRoot 'compose.log')
        } catch { Write-Warning "Could not save Compose logs: $_" }
        & docker @composeArgs down --volumes --rmi local
        if ($LASTEXITCODE) { throw "Cleanup failed for $project. Retained $recordPath." }
    } elseif ($record.kind -eq 'process') {
        $process = Get-Process -Id $record.pid -ErrorAction SilentlyContinue
        if ($process) {
            if ($process.Path -ne $executable -or $process.StartTime.ToUniversalTime().Ticks -ne $record.started) {
                throw "Refusing to stop a different process with PID $($record.pid)."
            }
            $process.Kill($true)
            if (!$process.WaitForExit(10000)) { throw "Server did not exit. Retained $recordPath." }
        }
    } else {
        throw "Unknown server identity: $recordPath"
    }
    Remove-Item -LiteralPath $recordPath
}

function Start-AgarSession {
    $checkPort = Join-Path $PSScriptRoot '../ci/assert-agar-loopback-port.ps1'
    & $checkPort 20000 tcp
    & $checkPort 20001 udp
    & $checkPort 20080 tcp
    New-Item -ItemType Directory -Path $artifactRoot | Out-Null
    Write-Host "Session: $SessionId  Logs: $artifactRoot"
    $record = @{ session = $SessionId; checkout = $repoRoot }
    if ($UseLocalPersistence) {
        $build = @('build', (Join-Path $sampleRoot 'Server/Hotfix/Server.Hotfix.csproj'), '-c', 'Debug')
        if (!$Restore) { $build += '--no-restore' }
        & dotnet @build
        if ($LASTEXITCODE) { throw 'Agar build failed. Use -Restore if assets are missing.' }
        $launch = @{
            FilePath = $executable
            WorkingDirectory = $appDir
            RedirectStandardOutput = Join-Path $artifactRoot 'server.out.log'
            RedirectStandardError = Join-Path $artifactRoot 'server.err.log'
            PassThru = $true
        }
        if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
        foreach ($key in 'DOTNET_ENVIRONMENT','Lakona__Feature','Lakona__Node__Id','Lakona__Endpoints') {
            Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue
        }
        $process = Start-Process @launch
        try {
            $record.kind = 'process'
            $record.pid = $process.Id
            $record.started = $process.StartTime.ToUniversalTime().Ticks
            $record | ConvertTo-Json | Set-Content -LiteralPath $recordPath
        } catch {
            if (!$process.HasExited) { $process.Kill($true) }
            throw
        }
    } else {
        if (!(Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker Compose is required.' }
        Write-SessionCompose
        $record.kind = 'compose'
        $record.project = $project
        $record | ConvertTo-Json | Set-Content -LiteralPath $recordPath
        & docker @composeArgs up --build --detach single-1
        if ($LASTEXITCODE) { throw "Compose startup failed for $project." }
    }

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        if ($UseLocalPersistence -and $process.HasExited) { throw "Agar exited. See $artifactRoot." }
        try {
            $response = Invoke-WebRequest 'http://127.0.0.1:20080/_lakona/health/ready' -TimeoutSec 2
            if ($response.StatusCode -eq 200) { return }
        } catch { }
        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Agar readiness timed out. See $artifactRoot."
}

if ($Stop) {
    Stop-AgarSession
    return
}
Assert-UnityMcpPrerequisites
try {
    Start-AgarSession
    Write-Host "Ready. Run PlayMode through MCP. Cleanup: pwsh -NoProfile -File `"$PSCommandPath`" -Stop -SessionId $SessionId"
} catch {
    if (Test-Path -LiteralPath $recordPath) {
        Stop-AgarSession
    }
    throw
}
