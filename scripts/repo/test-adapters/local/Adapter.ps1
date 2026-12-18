Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1') -DisableNameChecking
Import-Module (Join-Path $PSScriptRoot '../../ValidationSteps.psm1') -DisableNameChecking

function Assert-LocalTestSafety {
    param([string]$Root, [string]$Project)
    if ($Project -cne 'scripts/repo/UnifiedTesting.Tests.ps1') { throw 'No source-reviewed local test qualification for this project.' }
    $qualification = Import-PowerShellDataFile (Join-Path $Root 'scripts/repo/test-adapters/local/Safety.psd1')
    $closure = @(
        'scripts/repo/test-library/Policy.ps1', 'scripts/repo/UnifiedTesting.Tests.ps1',
        'scripts/repo/test-adapters/local/Adapter.ps1', 'scripts/repo/test-adapters/local-container/Adapter.ps1',
        'scripts/repo/test-adapters/remote-container/Adapter.ps1', 'scripts/repo/test-adapters/sandbox/Adapter.ps1',
        'scripts/repo/test-library/SourceSnapshot.psm1', 'infra/buildtest/runner/RunnerTimeout.ps1',
        'scripts/repo/test-library/TargetSelection.Tests.ps1', 'scripts/repo/test-library/ResultAcceptance.Tests.ps1',
        'scripts/repo/test-library/FacadeDispatch.Tests.ps1', 'scripts/repo/test.ps1',
        'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1', 'scripts/repo/test-library/CoreCapabilityMatrix.ps1',
        'infra/buildtest/runner/RunnerResult.ps1', 'scripts/repo/test-library/Testing.psm1',
        'scripts/repo/test-library/CoreTestFailureDiagnostics.ps1', 'scripts/repo/ValidationSteps.psm1',
        'scripts/repo/test-adapters/remote-container/Receipt.Tests.ps1'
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

function Get-TestAdapterExecutionId {
    param($Request, $Files, [string]$Root, $Tests)
    throw 'Host execution cannot certify a required CORE capability lane.'
}

function Invoke-TestAdapter {
    param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
    $Result.execution = [pscustomobject]@{ technology = 'local host'; providerRunId = $Request.runId }
    if ($Request.buildOnly) {
        $project = if ($Request.project) { Join-Path $Root $Request.project } else { Join-Path $Root 'dirs.proj' }
        $log = Join-Path $OutputPath 'build.log'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $lock = Get-BotNexusValidationLock -TimeoutSeconds $TimeoutSeconds
        if (-not $lock.Acquired) {
            $owner = if ($null -eq $lock.Owner) { 'unknown owner' } else { "PID $($lock.Owner.Pid) on $($lock.Owner.Machine), held since $($lock.Owner.AcquiredUtc)" }
            $Result.status = 'timed-out'; $Result.exitCode = 124; $Result.completion.timedOut = $true
            $Result.failureReason = "Global validation lock $($lock.Path) blocked host build after $($lock.WaitedSeconds)s: $owner (state: $($lock.OwnerState))."
            throw $Result.failureReason
        }
        try {
            $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds)
            if ($remaining -le 0) {
                $Result.status = 'timed-out'; $Result.exitCode = 124; $Result.completion.timedOut = $true
                throw 'Host build deadline expired while acquiring the global validation lock.'
            }
            $run = Invoke-BoundedProcess -FilePath dotnet -ArgumentList @('build', $project, '--nologo', '--tl:off') -LogPath $log -TimeoutSeconds $remaining -WorkingDirectory $Root
        }
        finally {
            Remove-BotNexusValidationLock -Lock $lock
        }
        $Result.evidence = @($log)
        $Result.build = [pscustomobject]@{ status = $(if ($run.ExitCode -eq 0 -and -not $run.TimedOut) { 'passed' } else { 'failed' }); exitCode = $run.ExitCode }
        $Result.completion.timedOut = $run.TimedOut
        $Result.completion.processExited = -not $run.TimedOut
        $Result.status = if ($run.TimedOut) { 'timed-out' } elseif ($run.ExitCode -eq 0) { 'completed' } else { 'failed' }
        $Result.exitCode = if ($run.TimedOut) { 124 } else { $run.ExitCode }
        return
    }
    Assert-LocalTestSafety -Root $Root -Project $Request.project
    $testPath = Join-Path $Root $Request.project
    $xmlPath = Join-Path $OutputPath 'focused.xml'
    $discoveryPath = Join-Path $OutputPath 'focused-discovery.json'
    $log = Join-Path $OutputPath 'focused.log'
    # Only the hash-qualified synthetic fixture closure executes here, never product code.
    $command = @'
Import-Module Pester -MinimumVersion 5.4 -MaximumVersion 5.999
$configuration = New-PesterConfiguration
$configuration.Run.Path = '__TEST_PATH__'
$configuration.Run.SkipRun = $true
$configuration.Run.PassThru = $true
$discovered = Invoke-Pester -Configuration $configuration
if ($discovered.FailedCount -ne 0 -or $discovered.TotalCount -le 0) { throw 'Focused discovery failed or found no cases.' }
@{ version = 1; runId = '__RUN_ID__'; candidateFingerprint = '__FINGERPRINT__'; expectedCases = $discovered.TotalCount } |
    ConvertTo-Json | Set-Content -LiteralPath '__DISCOVERY_PATH__' -Encoding utf8NoBOM
$configuration.Run.SkipRun = $false
$configuration.Run.PassThru = $false
$configuration.Run.Exit = $true
$configuration.TestResult.Enabled = $true
$configuration.TestResult.OutputPath = '__RESULT_PATH__'
Invoke-Pester -Configuration $configuration
'@
    $command = $command.Replace('__TEST_PATH__', $testPath.Replace("'", "''")).Replace('__RESULT_PATH__', $xmlPath.Replace("'", "''"))
    $command = $command.Replace('__RUN_ID__', $Request.runId).Replace('__FINGERPRINT__', $Request.candidate.fingerprint).Replace('__DISCOVERY_PATH__', $discoveryPath.Replace("'", "''"))
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $run = Invoke-BoundedProcess -FilePath pwsh -ArgumentList @('-NoProfile', '-EncodedCommand', $encoded) -LogPath $log -TimeoutSeconds $TimeoutSeconds -WorkingDirectory $Root
    $Result.evidence = @($log)
    $Result.completion.timedOut = $run.TimedOut
    $Result.completion.processExited = -not $run.TimedOut
    $Result.exitCode = if ($run.TimedOut) { 124 } else { $run.ExitCode }
    $Result.status = if ($run.TimedOut) { 'timed-out' } else { 'failed' }
    if (-not (Test-Path -LiteralPath $xmlPath -PathType Leaf)) { throw 'Focused test evidence is missing.' }
    $discovery = Get-Content -LiteralPath $discoveryPath -Raw | ConvertFrom-Json
    if ($discovery.version -ne 1 -or $discovery.runId -cne $Request.runId -or
        $discovery.candidateFingerprint -cne $Request.candidate.fingerprint -or
        ($discovery.expectedCases -isnot [int] -and $discovery.expectedCases -isnot [long]) -or
        $discovery.expectedCases -le 0) { throw 'Invalid focused case discovery evidence.' }
    [xml]$report = Get-Content -LiteralPath $xmlPath -Raw
    $cases = @($report.SelectNodes('//test-case'))
    $passed = @($cases | Where-Object { $_.result -eq 'Success' }).Count
    $failed = @($cases | Where-Object { $_.result -eq 'Failure' }).Count
    $skipped = $cases.Count - $passed - $failed
    $Result.tests = [pscustomobject]@{
        total = $cases.Count; executed = $passed + $failed; passed = $passed; failed = $failed; skipped = $skipped
        fixtureFailures = $skipped; isComplete = ($cases.Count -gt 0 -and $failed -eq 0 -and $skipped -eq 0)
        failureReason = $(if ($failed -gt 0 -or $skipped -gt 0 -or $cases.Count -eq 0) { 'focused-incomplete' } else { $null })
    }
    $Result.rawTests = [pscustomobject]@{ total = $cases.Count; passed = $passed; failed = $failed; skipped = $skipped; other = 0 }
    $Result.build = [pscustomobject]@{ status = 'passed'; exitCode = 0 }
    $Result.completion.expectedProjects = @($Request.project)
    $Result.completion.completedProjects = @($Request.project)
    $Result.completion.expectedCases = $discovery.expectedCases
    $Result.completion.completedCases = $cases.Count
    $Result.skipPolicy = [pscustomobject]@{ accepted = ($skipped -eq 0); policy = 'zero-skips'; judgment = "$skipped skips" }
    $Result.evidence += $xmlPath
    $Result.evidence += $discoveryPath
    if ($run.ExitCode -eq 0 -and -not $run.TimedOut -and $Result.tests.isComplete) { $Result.status = 'completed' }
}
