# Keep the selection and the evidence required from that selection together.
function Get-LakonaTestPolicy {
    param([string] $Suite)

    $cluster = 'Lakona.Game.Cluster.Tests'
    switch ($Suite) {
        'Project' { return @{ AllowSkipped = $true } }
        'Repository' {
            return @{
                AllowSkipped = $true
                Cases = @('Lakona.RepositoryGuards.Tests.PackageVersions.PackageVersionGraphRepositoryTests.Package_versions_are_bumped_for_changed_dependency_graph',
                          (Get-LakonaTestPolicy HubVersion).Cases[0])
            }
        }
        'RequiredProject' { return @{} }
        'ReleaseClusterRpc' {
            return @{ AllowSkipped = $true; Cases = (Get-LakonaTestPolicy CacheAllocation).Cases }
        }
        'CacheAllocation' {
            $method = 'Lakona.Game.Cluster.Rpc.Tests.ClusterClientFactoryTests.Warm_cache_hits_reuse_the_client'
            return @{
                Filter = "FullyQualifiedName=$method"
                Cases = @("$method(contactOnly: False)", "$method(contactOnly: True)")
            }
        }
        'ClusterScenarios' {
            $class = "$cluster.ClusterMembershipScenarioTests"
            return @{ Filter = "FullyQualifiedName~$class"; Classes = @($class) }
        }
        { $_ -in 'InMemory', 'Postgres', 'Redis', 'MySql' } {
            $class = "$cluster.$($Suite)MembershipTableTests"
            return @{
                Filter = "Category=$($Suite)Integration"
                Membership = $class
                Cases = @("$class.NewTableStartsEmptyAtVersionZeroWithoutABuildTag",
                          "$class.ConcurrentAllocationsReturnDistinctGenerations")
            }
        }
        'MembershipPermissions' {
            $class = "$cluster.MembershipPermissionTests"
            return @{
                Filter = 'Category=MembershipPermissions'
                Cases = @("$class.PostgreSQL_runtime_grants", "$class.MySQL_runtime_grants")
            }
        }
        'Actors' {
            $classes = @(
                'Lakona.Game.Server.Tests.Actors.ActorActivationCatalogTests'
                'Lakona.Game.Server.Tests.Cluster.Actors.DistributedActorDirectoryTests'
                'Lakona.Game.Server.Tests.RemoteActorInvokerTests'
            )
            return @{
                Filter = ($classes | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
                Classes = $classes
            }
        }
        'HubVersion' {
            return @{
                Filter = 'HubVersion'
                Cases = @('Lakona.RepositoryGuards.Tests.HubVersions.HubVersionRepositoryTests.HubVersion_is_bumped_for_changed_release_inputs')
            }
        }
        'WindowsInstaller' {
            $class = 'Lakona.Hub.Tests.WindowsInstallerAcceptanceTests'
            return @{ Filter = "FullyQualifiedName~$class"; Cases = @("$class.Native_install_repair_and_uninstall") }
        }
        'UnityRepository' {
            return @{
                Filter = 'FullyQualifiedName~Unity'
                Classes = @('Lakona.RepositoryGuards.Tests.UnityMetaGuidRepositoryTests',
                            'Lakona.RepositoryGuards.Tests.UnityPackageTrackingRepositoryTests')
            }
        }
        'UnityProjects' {
            return @{
                Filter = 'FullyQualifiedName~RpcUnitySamples|FullyQualifiedName~DependencyPlannerTests'
                Classes = @('Lakona.ProjectSystem.Tests.Planning.DependencyPlannerTests')
                Cases = @('Lakona.ProjectSystem.Tests.Integration.ProjectSystemArchitectureScanTests.RpcUnitySamples_OwnContractsOutsideClientProjects')
            }
        }
        default { throw "Unknown test suite '$Suite'." }
    }
}

function Assert-LakonaTestRun {
    param(
        [Parameter(Mandatory)] [string] $Result,
        [Parameter(Mandatory)] [string] $Assembly,
        [Parameter(Mandatory)] [string] $Suite,
        [string] $ContractResult
    )

    $policy = Get-LakonaTestPolicy $Suite
    if (!(Test-Path -LiteralPath $Result -PathType Leaf)) { throw "Missing TRX for $Suite at $Result" }
    $xml = [xml]::new()
    $xml.Load($Result)
    $run = $xml.TestRun
    if ($run.ResultSummary.outcome -cne 'Completed') { throw "Incomplete test run for $Suite at $Result" }

    # VSTest skip counters can disagree with individual outcomes. Match each
    # result to its execution and method, including the originating assembly.
    $definitions = @{}
    foreach ($test in $run.TestDefinitions.UnitTest) {
        $definitions.Add($test.Execution.id, $test)
    }
    $classes = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $cases = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $methods = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $passed = 0
    foreach ($row in $run.Results.UnitTestResult) {
        $definition = $definitions[$row.executionId]
        $method = $definition.TestMethod
        $source = [IO.Path]::GetFileName(([string]$method.codeBase).Replace('\', '/'))
        if (!$definition -or $definition.id -ne $row.testId -or
            !$method.className -or !$method.name -or !$row.testName) {
            throw "Unexpected test identity in $Result for $Assembly"
        }
        if ($source -ine $Assembly) {
            throw "Unexpected test identity in $Result. Expected '$Assembly', found '$source' for '$($row.testName)'."
        }
        $definitions.Remove($row.executionId)
        if ($policy.AllowSkipped -and $row.outcome -ceq 'NotExecuted') { continue }
        if ($row.outcome -cne 'Passed') { throw "$($row.testName) reported $($row.outcome) in $Result" }
        $passed++
        [void]$classes.Add($method.className)
        $identity = "$($method.className).$($method.name)"
        if ($row.testName -ceq $identity -or $row.testName.StartsWith("$identity(", [StringComparison]::Ordinal)) {
            [void]$methods.Add($row.testName)
        }
        [void]$cases.Add($row.testName)
    }

    if (!$cases.Count) { throw "No tests passed for $Suite in $Result" }
    if ($definitions.Count) { throw "Missing test results in $Result" }
    foreach ($class in $policy.Classes) {
        if (!$classes.Contains($class)) { throw "Missing required test class $class in $Result" }
    }
    foreach ($case in $policy.Cases) {
        if (!$methods.Contains($case)) { throw "Missing required test case $case in $Result" }
    }

    if ($policy.Membership -and $Suite -ne 'InMemory') {
        if (!$ContractResult) { throw "Missing InMemory contract for $Suite" }
        $reference = Assert-LakonaTestRun -Result $ContractResult -Assembly $Assembly -Suite InMemory
        $prefix = (Get-LakonaTestPolicy InMemory).Membership + '.'
        foreach ($case in $reference.Cases) {
            if (!$case.StartsWith($prefix, [StringComparison]::Ordinal)) { throw "Unexpected InMemory case $case" }
            $required = $policy.Membership + '.' + $case.Substring($prefix.Length)
            if (!$methods.Contains($required)) { throw "Missing shared contract case $required in $Result" }
        }
    }
    return [pscustomobject]@{ Cases = $cases; Passed = $passed; Result = $Result }
}
