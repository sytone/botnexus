Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1') -DisableNameChecking

function Invoke-TestAdapter {
    param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
    $Result.execution = [pscustomobject]@{ technology = 'local host'; providerRunId = $Request.runId }
    if ($Request.buildOnly) {
        $project = if ($Request.project) { Join-Path $Root $Request.project } else { Join-Path $Root 'dirs.proj' }
        $log = Join-Path $OutputPath 'build.log'
        $run = Invoke-BoundedProcess -FilePath dotnet -ArgumentList @('build', $project, '--nologo', '--tl:off') -LogPath $log -TimeoutSeconds $TimeoutSeconds -WorkingDirectory $Root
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
