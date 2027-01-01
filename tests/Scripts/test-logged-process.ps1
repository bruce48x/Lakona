#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '../..')
. (Join-Path $repo 'scripts/testing/LoggedProcess.ps1')
foreach ($runner in 'scripts/run-e2e.ps1', 'scripts/game/ci/verify-lakona-tool-godot.ps1') {
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo $runner), [ref]$null, [ref]$errors)
    if ($errors.Count) { throw ($errors | Out-String) }
    foreach ($definition in $ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -in 'Complete-E2ECase', 'Stop-GodotValidation'
    }, $false)) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
}

function Assert-Failure([scriptblock] $Action, [string] $Expected) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notmatch $Expected) { throw }
        return
    }
    throw "Expected failure matching $Expected."
}

function New-ProcessRecord([bool] $Exited, [Threading.Tasks.Task] $Copy) {
    $child = [pscustomobject]@{ Id = 81; HasExited = $Exited; Disposed = $false }
    $child | Add-Member ScriptMethod WaitForExit { param($timeout) $this.HasExited }
    $child | Add-Member ScriptMethod Kill { param($tree) if (!$tree) { throw "Expected tree kill." } }
    $child | Add-Member ScriptMethod Dispose { $this.Disposed = $true }
    [pscustomobject]@{
        Process = $child
        StandardOutput = [IO.MemoryStream]::new()
        StandardError = [IO.MemoryStream]::new()
        StandardOutputCopy = $Copy
        StandardErrorCopy = [Threading.Tasks.Task]::CompletedTask
    }
}

$dir = Join-Path ([IO.Path]::GetTempPath()) ("lakona-process-" + [guid]::NewGuid().ToString('N'))
$child = (Get-Process -Id $PID).Path
try {
    $log = Join-Path $dir 'command with spaces.log'
    $result = Invoke-LoggedNativeCommand -FilePath $child -LogPath $log -TimeoutSeconds 60 -ArgumentList @(
        '-NoProfile', '-Command', @'
for ($i = 0; $i -lt 8192; $i++) { [Console]::Error.WriteLine('E' * 128) }
[Console]::Error.WriteLine('stderr-last')
[Console]::Out.WriteLine('stdout-last')
exit 19
'@
    )
    if ($result.ExitCode -ne 19 -or $result.Tail -notmatch 'stderr-last' -or
        $result.Tail -notmatch 'stdout-last' -or (Get-Item $result.ErrorLogPath).Length -lt 1MB) {
        throw 'Lost output or exit status under stderr backpressure.'
    }

    $block = @('-NoProfile', '-Command', '[Console]::WriteLine($PID); Start-Sleep -Seconds 300')
    $running = Start-LoggedProcess -FilePath $child -Arguments $block -StandardOutputPath $log -StandardErrorPath "$log.err"
    try {
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while (!(Get-Content -Raw -LiteralPath $log)) {
            if ($deadline.Elapsed.TotalSeconds -gt 45) { throw 'Output was buffered until exit.' }
            Start-Sleep -Milliseconds 50
        }
        if ([int](Get-Content $log) -ne $running.Process.Id) { throw 'Wrong live log.' }
    } finally { Stop-LoggedProcess $running }

    $watch = [Diagnostics.Stopwatch]::StartNew()
    Assert-Failure { Invoke-LoggedNativeCommand -FilePath $child -LogPath $log -ArgumentList $block -TimeoutSeconds 3 } 'timed out'
    if ($watch.Elapsed.TotalSeconds -gt 45) { throw 'Stage timeout did not bound waiting.' }
    $childId = Get-Content -LiteralPath $log -Raw
    if ($childId -and (Get-Process -Id ([int]$childId) -ErrorAction SilentlyContinue)) { throw 'Timed-out process survived.' }

    $record = New-ProcessRecord $false ([Threading.Tasks.Task]::CompletedTask)
    Assert-Failure { Stop-LoggedProcess $record -TimeoutMilliseconds 10 } 'exit'
    if (!$record.Process.Disposed) { throw 'Missing process disposal.' }
    $record = New-ProcessRecord $true ([Threading.Tasks.TaskCompletionSource[bool]]::new().Task)
    Assert-Failure { Stop-LoggedProcess $record -TimeoutMilliseconds 10 } 'output'
    $record = New-ProcessRecord $true ([Threading.Tasks.Task]::FromException([IO.IOException]::new('write failure')))
    Assert-Failure { Stop-LoggedProcess $record -TimeoutMilliseconds 10 } 'write failure'

    # Both cleanup paths must keep trying independent resources and retain
    # the original failure even when a later cleanup action also fails.
    $result = @{ Runtime = 'PASS'; Error = 'Login failed' }
    $record = New-ProcessRecord $true ([Threading.Tasks.Task]::FromException([IO.IOException]::new('disk full')))
    Complete-E2ECase -Result $result -Server $record
    if ($result.Error -notmatch '^Login failed .*disk full') { throw 'Primary error was replaced.' }
    $result.Error = ''
    $record = New-ProcessRecord $true ([Threading.Tasks.Task]::FromException([IO.IOException]::new('late cleanup')))
    Complete-E2ECase -Result $result -Server $record
    if ($result.Error -notmatch 'late cleanup') { throw 'A successful client hid a cleanup failure.' }
    $invoked = [Collections.Generic.List[string]]::new()
    function Invoke-LoggedNativeCommand {
        param([switch] $RequireSuccess, $FilePath, $LogPath, $ArgumentList, $TimeoutSeconds)
        if (!$RequireSuccess -or $TimeoutSeconds -ne 7) { throw 'Unbounded Compose cleanup.' }
        $invoked.Add($ArgumentList[1])
        throw "Injected $($ArgumentList[1]) failure."
    }
    Complete-E2ECase -Result $result -ComposeArgs @('compose') -ComposeStarted $true -CommandTimeoutSeconds 7
    if (($invoked -join ',') -ne 'logs,down' -or $result.Error -notmatch 'late cleanup.*logs failure.*down failure') {
        throw "Missing cleanup evidence: $($result.Error)"
    }
    $first = New-ProcessRecord $true ([Threading.Tasks.Task]::CompletedTask)
    $last = New-ProcessRecord $true ([Threading.Tasks.Task]::FromException([IO.IOException]::new('final log')))
    $membershipContainer = 'test-only'
    function Invoke-Docker { throw 'injected container removal failure' }
    $cleanup = @(Stop-GodotValidation @($first, $last) $true)
    if (!$first.Process.Disposed -or !$last.Process.Disposed -or $cleanup.Count -ne 2 -or
        $cleanup[0].Message -notmatch 'final log' -or $cleanup[1].Message -notmatch 'container removal') {
        throw 'Godot cleanup must propagate all failures and release every resource.'
    }
    Write-Host 'Logged process contract: PASS'
} finally {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
}
