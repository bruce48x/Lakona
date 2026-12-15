#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$target = Join-Path $repoRoot 'scripts/game/local/test-agar-single-node-unity-mcp.ps1'
$session = [guid]::NewGuid().ToString('N')
$directory = Join-Path $repoRoot ".tmp/agar-single-node-unity-mcp/$session"
$recordPath = Join-Path $directory 'server.json'
$fixture = @{}
$fakeProcess = [pscustomobject]@{
    Path = Join-Path $repoRoot 'samples/Game.Unity.Agar/Server/App/bin/Debug/net10.0/Server.App'
    StartTime = [DateTime]::UtcNow
}
if ($IsWindows) { $fakeProcess.Path += '.exe' }
$fakeProcess | Add-Member ScriptMethod Kill { $fixture.killed = $true }
$fakeProcess | Add-Member ScriptMethod WaitForExit { $true }
function Get-Process { $fakeProcess }
function docker {
    if ($args -contains 'logs') { return }
    $fixture.invocations.Add(($args -join ' '))
    $global:LASTEXITCODE = $fixture.dockerExit
}
function Invoke-TestStop([string]$ExpectedError) {
    $record | ConvertTo-Json | Set-Content -LiteralPath $recordPath
    $failure = ''
    try { & $target -Stop -SessionId $session } catch { $failure = $_.Exception.Message }
    if ($failure -notlike $ExpectedError -or (Test-Path -LiteralPath $recordPath) -ne [bool]$ExpectedError) {
        throw "Unexpected cleanup outcome for $ExpectedError. Got '$failure'."
    }
}
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $fixture.invocations = [Collections.Generic.List[string]]::new()
    $fixture.dockerExit = 0
    $fixture.killed = $false
    $record = @{ session=$session; checkout=$repoRoot; kind='process'; pid=42; started=0 }
    Invoke-TestStop 'Refusing to stop*'
    $record.started = $fakeProcess.StartTime.Ticks
    $fakeProcess.Path += '.other'
    Invoke-TestStop 'Refusing to stop*'
    if ($fixture.killed) { throw 'Stopped an unrelated process.' }
    $fakeProcess.Path = $fakeProcess.Path.Replace('.other','')
    Invoke-TestStop ''
    if (!$fixture.killed) { throw 'Did not stop the owned process.' }

    $record.kind = 'compose'
    $record.project = 'unrelated'
    Invoke-TestStop 'Unknown server identity*'
    if ($fixture.invocations.Count) { throw 'Unexpected Compose cleanup.' }
    $record.project = "lakona-agar-mcp-$session"
    $fixture.dockerExit = 1
    Invoke-TestStop 'Cleanup failed*'
    $fixture.dockerExit = 0
    Invoke-TestStop ''
    if ($fixture.invocations.Count -ne 2 -or ($fixture.invocations | Where-Object { $_ -notlike "compose -p $($record.project) * down *" })) {
        throw 'Compose cleanup must target only the session project.'
    }
    Write-Host 'Agar single-node script contract: PASS'
} finally {
    if (Test-Path -LiteralPath $recordPath) { Remove-Item -LiteralPath $recordPath }
    $log = Join-Path $directory 'compose.log'
    if (Test-Path -LiteralPath $log) { Remove-Item -LiteralPath $log }
    Remove-Item -LiteralPath $directory
}
