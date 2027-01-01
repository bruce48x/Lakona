#Requires -Version 7.4
# Run after check-generated-code.ps1. Only the children of this test are owned here.
[CmdletBinding()]
param([ValidateSet('Debug', 'Release')] [string]$Configuration = 'Debug')

$ErrorActionPreference = 'Stop'
$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$timeout = [TimeSpan]::FromSeconds(25)

function Start-SampleTestProcess([string]$Sample, [int]$Port) {
    $info = [Diagnostics.ProcessStartInfo]::new('pwsh')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($arg in @('-NoProfile', '-File', "$PSScriptRoot/sample.ps1", '-Sample', $Sample,
                        '-Configuration', $Configuration, '-Run', '-SkipBuild', '-Port', $Port)) {
        $info.ArgumentList.Add($arg)
    }
    if ($Sample -ne 'Rpc.Unity.MemoryPack.Kcp') {
        $info.ArgumentList.Add('--keepalive-interval')
        $info.ArgumentList.Add('00:00:00.250')
    }
    $child = [Diagnostics.Process]::Start($info)
    $children.Add($child)
    [pscustomobject]@{
        Process = $child
        Errors = $child.StandardError.ReadToEndAsync()
    }
}

function Start-TestListener([string]$Sample, [string]$Scheme) {
    $type = if ($Scheme -eq 'udp') { 'Dgram' } else { 'Stream' }
    $protocol = if ($Scheme -eq 'udp') { 'Udp' } else { 'Tcp' }
    $socket = [Net.Sockets.Socket]::new('InterNetwork', $type, $protocol)
    try {
        $socket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
        $port = $socket.LocalEndPoint.Port
    } finally { $socket.Dispose() }

    $server = Start-SampleTestProcess $Sample $port
    $expected = "Listening on ${Scheme}://127.0.0.1:$port"
    if ($Scheme -eq 'ws') { $expected += '/ws' }
    $deadline = [Threading.CancellationTokenSource]::new($timeout)
    try {
        do {
            $line = $server.Process.StandardOutput.ReadLineAsync().WaitAsync($deadline.Token).GetAwaiter().GetResult()
            if ($null -eq $line) { throw "$Sample exited before readiness. $($server.Errors.Result)" }
        } until ($line -eq $expected)
        Write-Host "$Sample $line"
        $null = $server.Process.StandardOutput.ReadToEndAsync()
    } finally { $deadline.Dispose() }
    return $port
}

function Assert-Conflict([string]$Sample, [int]$Port) {
    $attempt = Start-SampleTestProcess $Sample $Port
    $output = $attempt.Process.StandardOutput.ReadToEndAsync()
    $attempt.Process.WaitForExitAsync().WaitAsync($timeout).GetAwaiter().GetResult() | Out-Null
    if ($attempt.Process.ExitCode -ne 1 -or !$attempt.Errors.Result.Contains("port $Port is already in use")) {
        throw "Expected a bind failure for $Sample on $Port. $($output.Result) $($attempt.Errors.Result)"
    }
}

function Assert-ConfiguredPing([int]$Port, [switch]$WebSocket) {
    # Observe the first frame before the sample's 15-second default interval.
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(6))
    $frame = [byte[]]::new(5)
    $client = if ($WebSocket) { [Net.WebSockets.ClientWebSocket]::new() } else { [Net.Sockets.TcpClient]::new() }
    try {
        if ($WebSocket) {
            $client.ConnectAsync([uri]"ws://127.0.0.1:$Port/ws", $deadline.Token).GetAwaiter().GetResult() | Out-Null
            $offset = 0
            while ($offset -lt $frame.Length) {
                $segment = [ArraySegment[byte]]::new($frame, $offset, $frame.Length - $offset)
                $result = $client.ReceiveAsync($segment, $deadline.Token).GetAwaiter().GetResult()
                if ($result.MessageType -ne 'Binary') { throw "Expected binary ping on $Port." }
                $offset += $result.Count
            }
        } else {
            $client.ConnectAsync([Net.IPAddress]::Loopback, $Port, $deadline.Token).AsTask().GetAwaiter().GetResult() | Out-Null
            $client.GetStream().ReadExactlyAsync([Memory[byte]]::new($frame), $deadline.Token).AsTask().GetAwaiter().GetResult() | Out-Null
        }
        # Four-byte length followed by RpcFrameType.KeepAlivePing.
        if ($frame[4] -ne 4) { throw "Expected an RPC keepalive ping on $Port, got $($frame[4])." }
        Write-Host "Observed configured keepalive on $Port."
    } finally {
        $client.Dispose()
        $deadline.Dispose()
    }
}

try {
    $tcp = Start-TestListener Rpc.Unity.MemoryPack.Tcp tcp
    $ws = Start-TestListener Rpc.Unity.Json.Websocket ws
    $udp = Start-TestListener Rpc.Unity.MemoryPack.Kcp udp

    Assert-Conflict Rpc.Unity.MemoryPack.Tcp $tcp
    Assert-Conflict Rpc.Unity.Json.Websocket $ws
    Assert-Conflict Rpc.Unity.MemoryPack.Kcp $udp
    foreach ($child in $children.GetRange(0, 3)) {
        if ($child.HasExited) { throw 'An existing server stopped during another launch.' }
    }
    Assert-ConfiguredPing $tcp
    Assert-ConfiguredPing $ws -WebSocket
    Write-Host 'All three sample listeners survived duplicate launches.'
} finally {
    foreach ($child in $children) {
        try {
            if (!$child.HasExited) { $child.Kill($true) }
            $child.WaitForExit(5000) | Out-Null
        } catch [InvalidOperationException] {
            if (!$child.HasExited) { throw }
        } finally { $child.Dispose() }
    }
}
