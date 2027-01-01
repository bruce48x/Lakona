param(
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][string]$IdFile,
    [int]$Port,
    [string]$Image,
    [switch]$Stop
)
$ErrorActionPreference = 'Stop'
if ($Name -cnotmatch '^lakona-framework-benchmark-[a-zA-Z0-9_.-]+$') {
    throw 'Redis container name must belong to this benchmark run.'
}

# Startup and shutdown are independent commands. Shutdown can arrive before the
# starter even opens its files. Serialize ownership transfer, not readiness.
$lockPath = "$IdFile.lock"
$closedPath = "$IdFile.closed"
$deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
do {
    try {
        $lease = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
        break
    }
    catch [IO.IOException] {
        if ([DateTimeOffset]::UtcNow -ge $deadline) { throw }
        Start-Sleep -Milliseconds 50
    }
} while ($true)

try {
    if ($Stop) {
        [IO.File]::WriteAllText($closedPath, $Name)
        if (![IO.File]::Exists($IdFile)) { return }
        $id = [IO.File]::ReadAllText($IdFile).Trim()
        if ($id -cnotmatch '^[a-f0-9]{64}$') {
            throw "Incomplete Redis creation record at $IdFile. Check $Name manually."
        }
        $record = & docker ps --all --no-trunc --filter "id=$id" --format '{{.ID}} {{.Label "dev.lakona.benchmark-owner"}}'
        if ($LASTEXITCODE -ne 0) { throw "Cannot verify Redis container $id." }
        if (!$record) { return }
        if ($record -cne "$id $Name") { throw "Redis ownership mismatch for $id. Refusing cleanup." }
        & docker rm --force --volumes $id
        if ($LASTEXITCODE -ne 0) { throw "Cannot remove Redis container $id." }
        return
    }

    if ([IO.File]::Exists($closedPath) -or [IO.File]::Exists($IdFile)) {
        throw 'Redis startup requires a fresh case directory.'
    }
    # Docker writes the full ID before start. Even a failed port bind leaves
    # the independent shutdown command enough evidence to clean up.
    $null = & docker create --cidfile $IdFile --name $Name --label dev.lakona.framework-benchmark=true `
        --label "dev.lakona.benchmark-owner=$Name" --publish "127.0.0.1:${Port}:6379" --tmpfs /data `
        $Image redis-server --save '' --appendonly no
    if ($LASTEXITCODE -ne 0 -or ![IO.File]::Exists($IdFile)) {
        throw "Cannot confirm Redis creation. Check $Name and $IdFile before retrying."
    }
    $id = [IO.File]::ReadAllText($IdFile).Trim()
    if ($id -cnotmatch '^[a-f0-9]{64}$') { throw "Invalid Redis container ID at $IdFile." }
    $null = & docker start $id
    if ($LASTEXITCODE -ne 0) { throw "Cannot start Redis container $id." }
}
finally { $lease.Dispose() }
$deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
do {
    $ping = & docker exec $id redis-cli ping 2>$null
    if ($LASTEXITCODE -eq 0 -and $ping -eq 'PONG') { break }
    if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Benchmark Redis did not become ready.' }
    Start-Sleep -Milliseconds 200
} while ($true)
@{ event = 'ready'; role = 'membership'; nodeId = 'redis'; endpoints = @{} } | ConvertTo-Json -Compress
while ($true) {
    Start-Sleep -Seconds 1
    $running = & docker inspect --format '{{.State.Running}}' $id 2>$null
    if ($LASTEXITCODE -ne 0 -or $running -ne 'true') { throw 'Benchmark Redis stopped unexpectedly.' }
}
