# Application-owned evidence assembly, never a provisioning or test execution path.
. (Join-Path $PSScriptRoot '../../infra/buildtest/runner/RunnerResult.ps1')
. (Join-Path $PSScriptRoot '../../infra/buildtest/runner/RunnerTimeout.ps1')

function Get-CoreCapabilityCoverage {
    param([object[]]$Lanes)
    if ($Lanes.Count -ne 3 -or @($Lanes.coreLane | Sort-Object -Unique).Count -ne 3 -or
        @($Lanes | Where-Object coreLane -NotIn @('windows', 'linux', 'provider')).Count -ne 0) {
        throw 'Every required CORE lane (windows, linux, provider) must be present exactly once.'
    }
    if (@($Lanes.runId | Sort-Object -Unique).Count -ne 3 -or
        @($Lanes.executionId | Sort-Object -Unique).Count -ne 3) { throw 'Independent lane execution identities are required.' }
    $coverage = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    $skipped = 0
    foreach ($lane in $Lanes) {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($case in $lane.cases) {
            if (-not $seen.Add($case.key)) { throw 'Duplicate CORE case identity in one lane.' }
            if ($case.outcome -notin @('Passed', 'NotExecuted')) { throw 'A lane failure or unknown outcome cannot be covered by another run.' }
            if (-not $coverage.ContainsKey($case.key)) {
                $coverage[$case.key] = [pscustomobject]@{
                    key = $case.key; className = $case.className; method = $case.method
                    passedIn = [Collections.Generic.List[string]]::new()
                }
            }
            if ($case.outcome -eq 'Passed') { $coverage[$case.key].passedIn.Add($lane.coreLane) }
            else { $skipped++ }
        }
    }
    $providerClasses = @(
        'BotNexus.Integration.ProviderTests.GitHubModelsIntegrationTests',
        'BotNexus.Integration.ProviderTests.AutoTitleRealLlmIntegrationTests'
    )
    foreach ($class in $providerClasses) {
        if (@($coverage.Values | Where-Object className -CEQ $class).Count -eq 0) { throw "Required provider coverage is absent: $class." }
    }
    if (@($coverage.Values | Where-Object method -CEQ 'WindowsCmdResolution').Count -eq 0) {
        throw 'Required Windows coverage is absent.'
    }
    $uncovered = @($coverage.Values | Where-Object {
        $_.passedIn.Count -eq 0 -or
        ($_.className -cin $providerClasses -and 'provider' -cnotin $_.passedIn) -or
        ($_.method -ceq 'WindowsCmdResolution' -and 'windows' -cnotin $_.passedIn)
    })
    if ($uncovered.Count -gt 0) { throw "Required CORE cases remain uncovered: $($uncovered.Count); first=$($uncovered[0].key)." }
    [pscustomobject]@{
        version = 1; requiredCases = $coverage.Count; coveredCases = $coverage.Count; rawSkipped = $skipped
        cases = @($coverage.Values | Sort-Object key)
    }
}

function Get-CoreMatrixCase {
    param([string[]]$Paths)
    foreach ($path in $Paths) {
        [xml]$document = Get-Content -LiteralPath $path -Raw
        $definitions = @{}
        foreach ($definition in $document.SelectNodes("//*[local-name()='TestDefinitions']/*[local-name()='UnitTest']")) {
            $id = $definition.GetAttribute('id')
            if (-not $id -or $definitions.ContainsKey($id)) { throw 'Missing or duplicate TRX test definition.' }
            $definitions[$id] = $definition
        }
        foreach ($row in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
            $definition = $definitions[$row.GetAttribute('testId')]
            if ($null -eq $definition) { throw 'TRX case has no independent test definition.' }
            $method = $definition.TestMethod
            $assembly = [IO.Path]::GetFileNameWithoutExtension($definition.GetAttribute('storage').Replace('\', '/')).ToLowerInvariant()
            $className = $method.GetAttribute('className')
            $methodName = $method.GetAttribute('name')
            $testName = $row.GetAttribute('testName')
            if (-not $assembly -or -not $className -or -not $methodName -or -not $testName) { throw 'Incomplete TRX case identity.' }
            [pscustomobject]@{
                key = (@($assembly, $className, $methodName, $testName) | ConvertTo-Json -Compress)
                className = $className; method = $methodName; outcome = $row.GetAttribute('outcome')
            }
        }
    }
}

function Import-CoreMatrixLane {
    param([string]$Path, $Request, [string]$Root)
    $resultHash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
    $lane = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    foreach ($field in @('head', 'baseRef', 'baseCommit', 'tree', 'fingerprint')) {
        if ($lane.candidate.$field -cne $Request.candidate.$field) { throw "CORE lane candidate mismatch: $field." }
    }
    if ($lane.candidate.sourceSnapshot.digest -cne $Request.candidate.sourceSnapshot.digest) { throw 'CORE lane source mismatch.' }
    if ($lane.version -ne 1 -or $lane.scope -cne 'core' -or $lane.coreLane -cnotin @('windows', 'linux', 'provider') -or
        $lane.buildOnly -ne $false -or $lane.project -or $lane.filter -or $lane.validationComplete -ne $false) {
        throw 'Only explicitly selected, noncertifying complete CORE lanes can enter a matrix.'
    }
    $directory = Split-Path -Parent ([IO.Path]::GetFullPath($Path))
    $files = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($file in $lane.evidenceHashes) {
        Assert-SourceSnapshotPath -Path $file.path
        $fullPath = Join-Path $directory $file.path
        if (-not $files.TryAdd($file.path, $fullPath) -or
            (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash -ine $file.sha256) {
            throw 'CORE lane evidence is duplicated or its hash changed.'
        }
    }
    $trx = @($files.Keys | Where-Object { $_.EndsWith('.trx', [StringComparison]::OrdinalIgnoreCase) } | ForEach-Object { $files[$_] })
    $tests = Get-RunnerTestResult -TrxPaths $trx -RequireZeroSkipped -MinimumTotal 12000
    $raw = Get-TrxCaseSummary -Paths $trx
    foreach ($field in @('total', 'executed', 'passed', 'failed', 'skipped', 'fixtureFailures', 'isComplete', 'failureReason')) {
        if ($lane.tests.$field -cne $tests.$field) { throw "CORE lane aggregate differs from retained TRX: $field." }
    }
    foreach ($field in @('total', 'passed', 'failed', 'skipped', 'other')) {
        if ($lane.rawTests.$field -ne $raw.$field) { throw "CORE lane raw counts differ: $field." }
    }
    $expected = @(Get-ExpectedProjectsForMode -Mode core -ExpectedProjects @(Get-ExpectedTestProjects -TestsRoot (Join-Path $Root 'tests')) -E2EProject 'BotNexus.Integration.E2E.Tests')
    if (@(Compare-Object $expected @($lane.completion.expectedProjects)).Count -ne 0 -or
        @(Get-UnfinishedTestProjects -ExpectedProjects $expected -CompletedAssemblies @(Get-CompletedTestAssemblies -TrxPaths $trx)).Count -gt 0) {
        throw 'CORE lane does not prove every independently expected project.'
    }
    Assert-UnifiedTestResult -Request $lane -Result $lane
    $execution = $lane.execution
    $executionId = $null
    switch ($lane.coreLane) {
        'windows' {
            if ($lane.target -cne 'sandbox' -or $execution.qualified -ne $true) { throw 'Windows lane requires qualified offline Windows Sandbox evidence.' }
            . (Join-Path $PSScriptRoot 'test-adapters/WindowsSandbox.ps1')
            if (-not $files.ContainsKey($execution.proofPath)) { throw 'Missing Sandbox source proof.' }
            Assert-WindowsSandboxReady -Request $lane -Proof (Get-Content -LiteralPath $files[$execution.proofPath] -Raw | ConvertFrom-Json)
            $executionId = "sandbox:$($lane.runId)"
        }
        { $_ -in @('linux', 'provider') } {
            if ($execution.operatingSystem -cne 'linux') { throw 'Linux/provider lane must prove Linux execution.' }
            if ($lane.target -ceq 'remote-container') {
                foreach ($name in @($execution.receiptPath, $execution.providerResultPath)) {
                    if (-not $files.ContainsKey($name)) { throw 'Missing qualified Azure lane evidence.' }
                }
                $receipt = Get-Content -LiteralPath $files[$execution.receiptPath] -Raw | ConvertFrom-Json
                $provider = Get-Content -LiteralPath $files[$execution.providerResultPath] -Raw | ConvertFrom-Json
                if ($receipt.runId -cne $execution.providerRunId -or $receipt.fingerprint -cne $lane.candidate.fingerprint) { throw 'Azure receipt lane identity mismatch.' }
                Assert-SourceSnapshotResult -Result $provider -Digest $lane.candidate.sourceSnapshot.digest -RunId $receipt.runId -Mode core
                Import-Module (Join-Path $PSScriptRoot 'RunnerReleaseCompatibility.psm1') -Force
                Assert-RunnerReleaseBinding -Binding $receipt.runnerRelease -ManifestPath $env:BOTNEXUS_RUNNER_RELEASE_MANIFEST `
                    -CandidateRoot $Root -DeployedImage $receipt.runnerRelease.image -Mode core -ExecutionConfiguration $receipt.executionConfiguration | Out-Null
                $executionId = "azure:$($receipt.runId)"
            }
            elseif ($lane.coreLane -ceq 'linux' -and $lane.target -ceq 'local-container') {
                foreach ($name in @($execution.inspectionPath, $execution.proofPath, 'worker-result.json')) {
                    if (-not $files.ContainsKey($name)) { throw 'Missing mount-free local-container lane proof.' }
                }
                $inspection = Get-Content -LiteralPath $files[$execution.inspectionPath] -Raw | ConvertFrom-Json
                Assert-TestContainer -Inspection $inspection
                if ($inspection.Id -cne $execution.container -or $inspection.Image -cne $execution.image) { throw 'Container lane identity mismatch.' }
                $worker = Get-Content -LiteralPath $files['worker-result.json'] -Raw | ConvertFrom-Json
                if ($worker.runId -cne $lane.runId -or $worker.execution.operatingSystem -cne 'linux') { throw 'Missing Linux worker proof.' }
                $proof = Get-Content -LiteralPath $files[$execution.proofPath] -Raw | ConvertFrom-Json
                Assert-SourceSnapshotResult -Result ([pscustomobject]@{
                    sourceSnapshot = $proof; runId = $lane.runId; mode = 'core'; exitCode = 0; tests = $tests
                }) -Digest $lane.candidate.sourceSnapshot.digest -RunId $lane.runId -Mode core
                $executionId = "$($execution.technology):$($inspection.Id)"
            }
            else { throw 'Provider lane requires the independently qualified Azure adapter; no new egress or credential transport is authorized.' }
        }
    }
    $cases = @(Get-CoreMatrixCase -Paths $trx)
    foreach ($file in $lane.evidenceHashes) {
        if ((Get-FileHash -LiteralPath $files[$file.path] -Algorithm SHA256).Hash -ine $file.sha256) { throw 'CORE lane evidence changed while reading.' }
    }
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $resultHash) { throw 'CORE lane result changed while reading.' }
    [pscustomobject]@{
        coreLane = $lane.coreLane; runId = $lane.runId; executionId = $executionId
        cases = $cases; result = $lane; path = [IO.Path]::GetFullPath($Path)
        resultSha256 = $resultHash
    }
}

function Invoke-CoreCapabilityMatrix {
    param([string[]]$Paths, $Request, $Result, [string]$Root, [string]$OutputPath)
    $lanes = @(foreach ($path in $Paths) { Import-CoreMatrixLane -Path $path -Request $Request -Root $Root })
    $coverage = Get-CoreCapabilityCoverage -Lanes $lanes
    $coveragePath = Join-Path $OutputPath 'case-coverage.json'
    $coverage | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $coveragePath -Encoding utf8NoBOM
    $Result.execution = [pscustomobject]@{
        technology = 'core-capability-matrix-v1'; requiredCases = $coverage.requiredCases
        coveredCases = $coverage.coveredCases; lanes = @($lanes | Select-Object coreLane, runId, executionId, path, resultSha256)
    }
    foreach ($lane in $lanes) {
        foreach ($field in @('total', 'executed', 'passed', 'failed', 'skipped', 'fixtureFailures')) { $Result.tests.$field += $lane.result.tests.$field }
        foreach ($field in @('total', 'passed', 'failed', 'skipped', 'other')) { $Result.rawTests.$field += $lane.result.rawTests.$field }
    }
    $Result.tests.isComplete = $true; $Result.tests.failureReason = $null
    $Result.build = [pscustomobject]@{ status = 'passed'; exitCode = 0 }
    $Result.completion.processExited = $true
    $Result.completion.expectedProjects = @($lanes[0].result.completion.expectedProjects)
    $Result.completion.completedProjects = @($Result.completion.expectedProjects)
    $Result.completion.completedCases = $Result.tests.total
    $Result.skipPolicy = [pscustomobject]@{ accepted = $true; policy = 'core-capability-matrix-v1'; judgment = 'Every retained skipped case has passing evidence in a capable exact-candidate lane.' }
    $Result.evidence = @($lanes.path) + @($coveragePath)
    $Result.status = 'completed'; $Result.exitCode = 0
}
