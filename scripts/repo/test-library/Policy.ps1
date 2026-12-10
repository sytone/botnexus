# Executable acceptance rules for docs/development/running-tests.md. No runtime launch here.
Set-StrictMode -Version Latest

function Assert-TestRequest {
    param(
        [string]$Scope, [string]$Target, [string]$Project, [string]$Filter,
        [switch]$BuildOnly, [string]$CoreLane = ''
    )
    if ($Scope -notin @('focused', 'core', 'full')) {
        throw 'Unsupported test scope or target.'
    }
    Get-TestAdapterPath -Target $Target | Out-Null
    if ($Scope -ne 'focused' -and ($Project -or $Filter)) { throw 'Project and filter require focused scope.' }
    if ($Scope -eq 'focused' -and -not $Project) { throw 'Focused scope requires a project.' }
    if ($Project) { Assert-SourceSnapshotPath -Path $Project.Replace('\', '/') }
    if ($CoreLane) {
        if ($Scope -cne 'core' -or $BuildOnly -or
            ($CoreLane -ceq 'windows' -and $Target -cne 'sandbox') -or
            ($CoreLane -ceq 'linux' -and $Target -cnotin @('local-container', 'remote-container')) -or
            ($CoreLane -ceq 'provider' -and $Target -cne 'remote-container') -or
            $CoreLane -cnotin @('windows', 'linux', 'provider')) { throw 'Unsupported required CORE lane/target combination.' }
    }
    if ($BuildOnly) { return }
    if ($Target -eq 'local') {
        if ($Scope -ne 'focused') { throw 'Platform suites require isolation.' }
        if ($Project -cne 'scripts/repo/UnifiedTesting.Tests.ps1') {
            throw 'Local focused execution requires source-reviewed host safety, not a project name or filter.'
        }
        if ($Filter) { throw 'The source-reviewed local script does not support a filter.' }
    }
}

function Assert-LocalTestSafety {
    param([string]$Root, [string]$Project)
    if ($Project -cne 'scripts/repo/UnifiedTesting.Tests.ps1') { throw 'No source-reviewed local test qualification for this project.' }
    $qualification = Import-PowerShellDataFile (Join-Path $Root 'scripts/repo/LocalTestSafety.psd1')
    $closure = @(
        'scripts/repo/test-library/Policy.ps1', 'scripts/repo/UnifiedTesting.Tests.ps1',
        'scripts/repo/test-adapters/local/Adapter.ps1', 'scripts/repo/test-adapters/local-container/Adapter.ps1',
        'scripts/repo/test-adapters/remote-container/Adapter.ps1', 'scripts/repo/test-adapters/sandbox/Adapter.ps1',
        'scripts/repo/test-library/SourceSnapshot.psm1', 'infra/buildtest/runner/RunnerTimeout.ps1',
        'scripts/repo/Invoke-PreCommitValidation.ps1', 'scripts/repo/Get-ValidationMode.ps1',
        'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1', 'scripts/repo/test-library/CoreCapabilityMatrix.ps1',
        'infra/buildtest/runner/RunnerResult.ps1', 'scripts/repo/test-library/Testing.psm1',
        'scripts/repo/test-library/CoreTestFailureDiagnostics.ps1'
    )
    if ($qualification.Version -ne 1 -or @($qualification.Files).Count -ne $closure.Count -or
        @($qualification.Files.Path | Sort-Object -Unique).Count -ne $closure.Count) { throw 'Invalid local safety qualification version or closure.' }
    foreach ($entry in $qualification.Files) {
        if ($entry.Path -cnotin $closure -or $entry.Sha256 -notmatch '^[a-fA-F0-9]{64}$') { throw 'Invalid local safety qualification path or hash.' }
        $path = Join-Path $Root $entry.Path
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $entry.Sha256) {
            throw "Local test safety review is stale: $($entry.Path). Use isolation or renew the source review."
        }
    }
}

function Assert-TestContainer {
    param($Inspection)
    if (@($Inspection.Mounts).Count -ne 0) { throw 'Test containers must have zero host or volume mounts.' }
    if ($Inspection.HostConfig.NetworkMode -cne 'none') { throw 'Test container network must be none; live gateway access is forbidden.' }
    if ($Inspection.HostConfig.Privileged -ne $false -or $Inspection.HostConfig.PidMode -eq 'host' -or $Inspection.HostConfig.IpcMode -eq 'host') {
        throw 'Test containers must not share privileged host, PID or IPC state.'
    }
}

function Get-EmptyUnifiedTestResult {
    param($Request)
    [pscustomobject][ordered]@{
        version = 1; runId = $Request.runId; candidate = $Request.candidate
        scope = $Request.scope; target = $Request.target; project = $Request.project; filter = $Request.filter
        buildOnly = $Request.buildOnly; status = 'blocked'; exitCode = 1; failureReason = $null
        coreLane = $(if ($Request.PSObject.Properties['coreLane']) { $Request.coreLane } else { '' })
        validationComplete = $false; evidenceHashes = @()
        build = [pscustomobject]@{ status = 'not-run'; exitCode = $null }
        tests = [pscustomobject]@{ total = 0; executed = 0; passed = 0; failed = 0; skipped = 0; fixtureFailures = 0; isComplete = $false; failureReason = 'not-run' }
        rawTests = [pscustomobject]@{ total = 0; passed = 0; failed = 0; skipped = 0; other = 0 }
        completion = [pscustomobject]@{
            processExited = $false; timedOut = $false; cancelled = $false
            expectedProjects = @(); completedProjects = @(); unfinishedProjects = @()
            expectedCases = $null; completedCases = 0
        }
        skipPolicy = [pscustomobject]@{ accepted = $false; policy = 'RunnerResult-v1'; judgment = 'not-evaluated' }
        evidence = @(); execution = $null
    }
}

function Assert-UnifiedTestResult {
    param($Request, $Result)
    foreach ($field in @('version', 'runId', 'scope', 'target', 'project', 'filter', 'buildOnly')) {
        if ($Result.$field -cne $Request.$field) { throw "Result identity mismatch: $field." }
    }
    $coreLane = if ($Request.PSObject.Properties['coreLane']) { $Request.coreLane } else { '' }
    if ($coreLane) {
        if ($Result.coreLane -cne $coreLane) { throw 'CORE lane identity mismatch.' }
        Assert-TestRequest -Scope $Request.scope -Target $Request.target -Project $Request.project -Filter $Request.filter -CoreLane $coreLane -BuildOnly:$Request.buildOnly
    }
    foreach ($field in @('head', 'fingerprint')) {
        if ($Result.candidate.$field -cne $Request.candidate.$field) { throw "Result candidate mismatch: $field." }
    }
    if ($Result.candidate.sourceSnapshot.digest -cne $Request.candidate.sourceSnapshot.digest) { throw 'Result candidate source mismatch.' }
    if ($Result.status -ne 'completed' -or $Result.exitCode -ne 0 -or $Result.build.status -ne 'passed' -or $Result.build.exitCode -ne 0) {
        throw 'Execution/build did not complete successfully.'
    }
    if (@($Result.evidence).Count -eq 0) { throw 'Missing execution evidence.' }
    $completion = $Result.completion
    if ($completion.processExited -ne $true -or $completion.timedOut -ne $false -or $completion.cancelled -ne $false) {
        throw 'Invalid process completion evidence.'
    }
    if ($Request.buildOnly) { return }
    if (@($completion.expectedProjects).Count -eq 0 -or @($completion.unfinishedProjects).Count -gt 0) { throw 'Incomplete expected project set.' }
    foreach ($project in $completion.expectedProjects) {
        if ($project -notin $completion.completedProjects) { throw "Missing completed project: $project." }
    }
    $tests = $Result.tests
    foreach ($field in @('total', 'executed', 'passed', 'failed', 'skipped', 'fixtureFailures')) {
        if (($tests.$field -isnot [int] -and $tests.$field -isnot [long]) -or $tests.$field -lt 0) { throw "Invalid numeric test count: $field." }
    }
    if ($tests.isComplete -ne $true -or $tests.failureReason -or $tests.total -le 0 -or $tests.executed -le 0 -or
        $tests.failed -ne 0 -or $tests.fixtureFailures -ne 0 -or $tests.passed -ne $tests.executed -or
        $tests.total -ne ($tests.executed + $tests.skipped)) { throw 'Incomplete or inconsistent test counts.' }
    $raw = $Result.rawTests
    if ($raw.total -ne $tests.total -or $raw.passed -ne $tests.passed -or $raw.failed -ne $tests.failed -or
        $raw.skipped -ne $tests.skipped -or $raw.other -ne 0) { throw 'Aggregate counts disagree with raw terminal test rows.' }
    if ($Request.scope -in @('core', 'full') -and $tests.total -lt 12000) { throw 'Platform suite is below the existing 12000 test floor.' }
    $matrix = $Request.target -ceq 'capability-matrix'
    if ($matrix -and ($Result.execution.technology -cne 'core-capability-matrix-v1' -or
        $Result.execution.requiredCases -le 0 -or $Result.execution.requiredCases -ne $Result.execution.coveredCases -or
        @($Result.execution.lanes).Count -ne 3)) { throw 'Incomplete required capability matrix.' }
    if (($tests.skipped -ne 0 -and -not $coreLane -and -not $matrix) -or $Result.skipPolicy.accepted -ne $true) {
        throw 'Skip policy requires zero skipped cases or a complete required capability matrix.'
    }
    if ($completion.completedCases -ne $tests.total) { throw 'Completed case count does not match test results.' }
    if ($Request.scope -eq 'focused' -and ($null -eq $completion.expectedCases -or $completion.expectedCases -ne $completion.completedCases)) {
        throw 'Focused expected/completed case mismatch.'
    }

}

function Get-TrxCaseSummary {
    param([AllowEmptyCollection()][string[]]$Paths)
    $counts = [pscustomobject]@{ total = 0; passed = 0; failed = 0; skipped = 0; other = 0 }
    foreach ($path in $Paths) {
        [xml]$document = Get-Content -LiteralPath $path -Raw
        foreach ($row in $document.SelectNodes("//*[local-name()='UnitTestResult']")) {
            $counts.total++
            switch ($row.GetAttribute('outcome')) {
                'Passed' { $counts.passed++ }
                'Failed' { $counts.failed++ }
                'NotExecuted' { $counts.skipped++ }
                default { $counts.other++ }
            }
        }
    }
    return $counts
}
