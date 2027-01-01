# No Docker daemon required. The fake deliberately contains a same-name container.
$ErrorActionPreference = 'Stop'
$adapter = Join-Path $PSScriptRoot '../adapters/lakona'
$start = Join-Path $adapter 'redis.ps1'
$name = 'lakona-framework-benchmark-test-case'
$owned = 'a' * 64
$other = 'b' * 64
$removed = [Collections.Generic.List[string]]::new()
$folder = [IO.Directory]::CreateTempSubdirectory('redis-ownership-')
$state = @{ container = $other }

function docker {
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'create' {
            if ($state.container) { $global:LASTEXITCODE = 1; return }
            $state.container = $owned
            if ($args -contains '--cidfile') {
                [IO.File]::WriteAllText($args[1 + $args.IndexOf('--cidfile')], $owned)
            }
            $owned
        }
        'start' { $global:LASTEXITCODE = 1 }
        'ps' {
            if ($state.container -and $args -contains "id=$($state.container)") {
                "$($state.container) $($state.owner)"
            }
        }
        'rm' {
            $removed.Add($args[-1])
            $state.container = $null
        }
        default { throw "Unexpected Docker call $args" }
    }
}

function Invoke-FailedCreation([string]$Path) {
    try { & $start -Name $name -Port 12345 -Image fake -IdFile $Path }
    catch {
        if ($_.Exception.Message -notmatch 'Cannot confirm Redis creation|Cannot start Redis container|fresh case directory') { throw }
        return
    }
    throw 'Expected startup to fail.'
}

function Invoke-Cleanup([string]$Path) {
    & $start -Name $name -Stop -IdFile $Path
}

try {
    $state.owner = $name
    $path = Join-Path $folder.FullName 'existing.cid'
    Invoke-FailedCreation $path
    Invoke-Cleanup $path
    if ($removed.Count) { throw 'Cleanup removed an existing resource after failed creation.' }

    $state.container = $null
    $path = Join-Path $folder.FullName 'created.cid'
    Invoke-FailedCreation $path
    Invoke-Cleanup $path
    Invoke-Cleanup $path
    if ($removed.Count -ne 1 -or $removed[0] -cne $owned) { throw 'Owned resource was not retired exactly once by ID.' }

    $path = Join-Path $folder.FullName 'replaced.cid'
    Invoke-FailedCreation $path
    $state.container = $other
    Invoke-Cleanup $path
    if ($removed.Count -ne 1) { throw 'Cleanup removed a replacement.' }

    $state.container = $owned
    $state.owner = 'another-run'
    try {
        Invoke-Cleanup $path
        throw 'Cleanup accepted a different owner.'
    }
    catch { if ($_.Exception.Message -notmatch 'ownership mismatch') { throw } }
    if ($removed.Count -ne 1) { throw 'Cleanup removed an unrelated container.' }

    $path = Join-Path $folder.FullName 'late.cid'
    $state.container = $null
    Invoke-Cleanup $path
    Invoke-FailedCreation $path
    if ($state.container) { throw 'Late creation ran after cleanup.' }
    'Redis ownership tests passed.'
}
finally {
    $folder.Delete($true)
}
