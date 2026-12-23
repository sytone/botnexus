#requires -Version 7.0
<#
.SYNOPSIS
    Applies the fail-closed test-result contract to the CI core run (#3602).

.DESCRIPTION
    The `dotnet test` exit code only answers "did any test that ran fail?". It is silent on
    "did the tests run at all?": a run that discovers nothing, skips everything on a crashed
    fixture, or emits no TRX exits 0. On 2026-08-06 the E2E project carried 265 result rows
    with outcome="NotExecuted" -- 15 of 280 tests executed -- and the gate still exited 0.

    This script first requires the completion receipt written by Invoke-CiCore.ps1 to show a
    clean, fully attributed exit, then judges the TRX with `Get-RunnerTestResult` from
    RunnerResult.ps1. That contract fails closed on unrecognised skip reasons, uncorroborated or
    impossible counters, and a collapsed total. It is dot-sourced rather than copied so there
    is one definition of a trustworthy result.

.PARAMETER CompletionPath
    The completion receipt written by Invoke-CiCore.ps1.
.PARAMETER ResultsDirectory
    Directory containing the TRX files emitted by `dotnet test --logger trx`.

.PARAMETER MinimumTotal
    Floor for the total test count. A collapsed run is invisible to a pass/fail check -- one
    passing test satisfies "zero failed" exactly as well as 17,000 do -- so a filter typo or a
    project that silently stopped being discovered would otherwise certify green. Set well below
    observed counts so ordinary suite growth never trips it.

.PARAMETER SummaryPath
    Optional path to write the contract verdict as JSON, for artifact upload.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ResultsDirectory,
    [Parameter(Mandatory)][string] $CompletionPath,
    [int] $MinimumTotal = 0,
    [string] $SummaryPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Dot-sourced, never copied, so every caller judges runs by the same contract.
$contractScript = Join-Path $PSScriptRoot 'RunnerResult.ps1'
if (-not (Test-Path -LiteralPath $contractScript -PathType Leaf)) {
    throw "Test-result contract not found at $contractScript. CI cannot validate a run it cannot judge."
}
. $contractScript

if (-not (Test-Path -LiteralPath $CompletionPath -PathType Leaf)) {
    Write-Host "::error::No CORE completion receipt at $CompletionPath -- the test process did not prove it exited."
    exit 1
}
try {
    $completion = Get-Content -LiteralPath $CompletionPath -Raw | ConvertFrom-Json
}
catch {
    Write-Host "::error::CORE completion receipt is invalid: $($_.Exception.Message)"
    exit 1
}
$unfinishedProjects = @($completion.unfinishedProjects)
if ($completion.processExited -ne $true -or $completion.timedOut -eq $true -or $completion.exitCode -ne 0 -or $unfinishedProjects.Count -gt 0) {
    $unfinishedText = if ($unfinishedProjects.Count -gt 0) { $unfinishedProjects -join ', ' } else { '<none identified>' }
    Write-Host "::error::CORE execution did not terminate cleanly: processExited=$($completion.processExited) timedOut=$($completion.timedOut) exitCode=$($completion.exitCode) unfinishedProjects=$unfinishedText."
    exit 1
}

if (-not (Test-Path -LiteralPath $ResultsDirectory -PathType Container)) {
    # An absent results directory is itself a finding: the test step either never ran or never
    # emitted TRX. Failing here is the fail-closed behaviour this script exists to provide.
    Write-Host "::error::No test results directory at $ResultsDirectory -- the test run produced nothing to validate."
    exit 1
}

$trxPaths = @(
    Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty FullName
)

$result = Get-RunnerTestResult -TrxPaths $trxPaths -RequireZeroSkipped -MinimumTotal $MinimumTotal

$summary = [ordered]@{
    total           = $result.total
    executed        = $result.executed
    passed          = $result.passed
    failed          = $result.failed
    skipped         = $result.skipped
    fixtureFailures = $result.fixtureFailures
    isComplete      = $result.isComplete
    failureReason   = $result.failureReason
    minimumTotal    = $MinimumTotal
    trxFileCount    = $trxPaths.Count
}

if ($SummaryPath) {
    try {
        $parent = Split-Path -Parent $SummaryPath
        if ($parent -and -not (Test-Path -LiteralPath $parent)) {
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
        }
        $summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $SummaryPath
    }
    catch {
        # A diagnostic must never be able to change the verdict it is describing.
        Write-Host "::warning::Could not write contract summary to ${SummaryPath}: $($_.Exception.Message)"
    }
}

$line = "total=$($result.total) executed=$($result.executed) passed=$($result.passed) " +
        "failed=$($result.failed) skipped=$($result.skipped) " +
        "fixtureFailures=$($result.fixtureFailures) trxFiles=$($trxPaths.Count)"

if ($result.isComplete) {
    Write-Host "Test-result contract satisfied: $line"
    exit 0
}

Write-Host "::error::Test-result contract REJECTED this run: $($result.failureReason). $line (minimumTotal=$MinimumTotal)"
exit 1
