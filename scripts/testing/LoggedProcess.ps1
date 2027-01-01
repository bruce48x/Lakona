#Requires -Version 7.0
# Shared by the scaffold matrix and the generated Godot smoke run.
function Start-LoggedProcess {
    param(
        [Parameter(Mandatory)][string] $FilePath,
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][string] $StandardOutputPath,
        [Parameter(Mandatory)][string] $StandardErrorPath,
        [hashtable] $Environment = @{},
        [System.Collections.Generic.List[object]] $Owner
    )

    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $FilePath
    $info.WorkingDirectory = $PWD.ProviderPath
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    foreach ($entry in $Environment.GetEnumerator()) { $info.Environment[$entry.Key] = [string]$entry.Value }

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $record = [pscustomobject]@{
        Process = $process
        StandardOutput = $null
        StandardError = $null
        StandardOutputCopy = [Threading.Tasks.Task]::CompletedTask
        StandardErrorCopy = [Threading.Tasks.Task]::CompletedTask
    }
    $started = $false
    $transferred = $false
    try {
        # Open both files before starting the child. A one-byte buffer exposes
        # even short readiness lines while the process is still running.
        foreach ($key in 'StandardOutput', 'StandardError') {
            $path = if ($key -eq 'StandardOutput') { $StandardOutputPath } else { $StandardErrorPath }
            $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($path)
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $record.$key = [IO.FileStream]::new($path, [IO.FileMode]::Create, [IO.FileAccess]::Write,
                [IO.FileShare]::ReadWrite, 1, [IO.FileOptions]::Asynchronous)
        }
        $started = $process.Start()
        if (!$started) { throw "Could not start $FilePath." }
        $record.StandardOutputCopy = $process.StandardOutput.BaseStream.CopyToAsync($record.StandardOutput)
        $record.StandardErrorCopy = $process.StandardError.BaseStream.CopyToAsync($record.StandardError)
        if ($null -ne $Owner) { $Owner.Add($record) }
        $transferred = $true
        return $record
    } finally {
        if (!$transferred) {
            if ($started) { Stop-LoggedProcess $record }
            else {
                if ($record.StandardOutput) { $record.StandardOutput.Dispose() }
                if ($record.StandardError) { $record.StandardError.Dispose() }
                $process.Dispose()
            }
        }
    }
}

function Test-ProcessRunning {
    param([Parameter(Mandatory)] $Record)

    foreach ($copy in $Record.StandardOutputCopy, $Record.StandardErrorCopy) {
        if ($copy.IsFaulted) { $copy.GetAwaiter().GetResult() }
    }
    return !$Record.Process.HasExited
}

function Wait-LoggedProcessOutput {
    param([Parameter(Mandatory)] $Record, [int] $TimeoutMilliseconds = 10000)

    $watch = [Diagnostics.Stopwatch]::StartNew()
    if (!$Record.Process.WaitForExit($TimeoutMilliseconds)) {
        throw "Process $($Record.Process.Id) did not exit within ${TimeoutMilliseconds}ms."
    }
    $remaining = [Math]::Max(0, $TimeoutMilliseconds - [int]$watch.ElapsedMilliseconds)
    if (![Threading.Tasks.Task]::WaitAll(
            [Threading.Tasks.Task[]]@($Record.StandardOutputCopy, $Record.StandardErrorCopy), $remaining)) {
        throw "Timed out draining output from process $($Record.Process.Id)."
    }
    $Record.StandardOutput.Flush()
    $Record.StandardError.Flush()
}

function Stop-LoggedProcess {
    param([Parameter(Mandatory)] $Record, [int] $TimeoutMilliseconds = 10000)

    try {
        if (!$Record.Process.HasExited) {
            try { $Record.Process.Kill($true) }
            catch { if (!$Record.Process.HasExited) { throw } }
        }
        Wait-LoggedProcessOutput $Record -TimeoutMilliseconds $TimeoutMilliseconds
    } finally {
        try { $Record.StandardOutput.Dispose() }
        finally {
            try { $Record.StandardError.Dispose() }
            finally { $Record.Process.Dispose() }
        }
    }
}

function Invoke-LoggedNativeCommand {
    param(
        [Parameter(Mandatory)][string] $LogPath,
        [Parameter(Mandatory)][string] $FilePath,
        [Parameter(Mandatory)][string[]] $ArgumentList,
        [ValidateRange(1, 86400)][int] $TimeoutSeconds = 600,
        [switch] $RequireSuccess
    )

    $errorPath = "$LogPath.stderr"
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $record = Start-LoggedProcess -FilePath $FilePath -Arguments $ArgumentList `
        -StandardOutputPath $LogPath -StandardErrorPath $errorPath
    $failure = $null
    $cleanup = $null
    $exitCode = $null
    try {
        while (Test-ProcessRunning $record) {
            $remaining = $TimeoutSeconds * 1000 - [int]$watch.ElapsedMilliseconds
            if ($remaining -le 0) { throw "$FilePath timed out after ${TimeoutSeconds}s. Logs: $LogPath and $errorPath." }
            # A short wait lets PowerShell run finally on cancellation.
            if ($record.Process.WaitForExit([Math]::Min(200, $remaining))) { break }
        }
        $exitCode = $record.Process.ExitCode
    } catch { $failure = $_.Exception }
    finally {
        try { Stop-LoggedProcess $record }
        catch { $cleanup = $_.Exception }
    }
    if ($cleanup) {
        $cause = if ($failure) { $failure } else { [Exception]::new("$FilePath exit code $exitCode.") }
        throw [AggregateException]::new("Process cleanup failed. Logs: $LogPath and $errorPath.", [Exception[]]@($cause, $cleanup))
    }
    if ($failure) { throw $failure }
    $tail = (Get-Content -LiteralPath $LogPath, $errorPath -Tail 40) -join "`n"
    if ($RequireSuccess) {
        if ($exitCode) { throw "$FilePath failed with exit code $exitCode. Logs: $LogPath and $errorPath.`n$tail" }
        return
    }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Tail = $tail
        LogPath = $LogPath
        ErrorLogPath = $errorPath
    }
}
