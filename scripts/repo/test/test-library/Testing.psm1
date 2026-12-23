Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-BotNexusTestArguments {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('focused', 'impacted', 'unit', 'integration', 'architecture', 'e2e', 'browser', 'core')][string]$Scope,
        [string]$Project,
        [string]$ProjectsFile,
        [string]$Filter,
        [Parameter(Mandatory)][string]$ResultsDirectory,
        [string]$Configuration = 'Debug',
        [switch]$NoBuild
    )

    if ($Scope -eq 'focused' -and -not $Project -and -not $Filter) {
        throw 'Focused scope requires -Project or -Filter.'
    }
    if ($Scope -ne 'focused' -and $Project) {
        throw '-Project can only be used with focused scope.'
    }
    if ($Scope -eq 'impacted' -and -not $ProjectsFile) {
        throw 'Impacted scope requires a resolved project list.'
    }

    $target = if ($Project) { $Project } else { 'tests/dirs.proj' }
    $arguments = @('test', $target, '--nologo', '--tl:off', '-c', $Configuration,
        '--logger', 'trx;LogFilePrefix=tests', '--results-directory', $ResultsDirectory)
    if ($Scope -ne 'focused') { $arguments += "-p:BotNexusTestScope=$Scope" }
    if ($Scope -eq 'impacted') { $arguments += "-p:BotNexusTestProjectsFile=$ProjectsFile" }
    if ($Filter) { $arguments += @('--filter', $Filter) }
    if ($NoBuild) { $arguments += '--no-build' }
    return $arguments
}

function Get-BotNexusDefaultTestEnvironment {
    <#
    .SYNOPSIS
    Chooses the environment Invoke-Tests uses when -Environment is omitted.
    .DESCRIPTION
    Only pester, ci-core, and focused runs of a tests/unit project run on the host by default.
    Everything else defaults to local-container so test hosts and gateways stay isolated.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Scope,
        [string]$Project
    )

    if ($Scope -in @('pester', 'ci-core')) { return 'local' }
    if ($Scope -eq 'focused' -and $Project -and ($Project -replace '\\', '/') -match '^(\./)?tests/unit/') { return 'local' }
    return 'local-container'
}

function New-BotNexusTestResult {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Scope,
        [Parameter(Mandatory)][string]$Environment,
        [Parameter(Mandatory)][int]$ExitCode,
        [Parameter(Mandatory)][string]$OutputPath,
        [string[]]$TrxPaths = @(),
        [string]$LogPath,
        [bool]$ValidationComplete = $false
    )

    $counts = Get-BotNexusTrxCounts -TrxPaths $TrxPaths
    if ($ExitCode -eq 0 -and ($counts.Passed + $counts.Failed -eq 0 -or $counts.Failed -gt 0 -or $counts.Invalid)) {
        Write-Warning 'The runner exited successfully but the TRX did not establish a passing test run.'
        $ExitCode = 1
        $ValidationComplete = $false
    }
    [pscustomobject][ordered]@{
        version = 1
        scope = $Scope
        environment = $Environment
        exitCode = $ExitCode
        passed = $counts.Passed
        failed = $counts.Failed
        skipped = $counts.Skipped
        total = $counts.Total
        validationComplete = $ValidationComplete
        outputPath = $OutputPath
        trxPaths = @($TrxPaths)
        logPath = $LogPath
    }
}

function Get-BotNexusTrxCounts {
    [CmdletBinding()]
    param([string[]]$TrxPaths = @())

    $passed = 0
    $failed = 0
    $skipped = 0
    $total = 0
    $invalid = $false

    foreach ($trxPath in @($TrxPaths)) {
        if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
            Write-Warning "Missing TRX: $trxPath"
            $invalid = $true
            continue
        }

        try {
            [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
            $counters = $trx.TestRun.ResultSummary.Counters
            if ($null -ne $counters) {
                $passed += [int]$counters.GetAttribute('passed')
                $failed += [int]$counters.GetAttribute('failed')
                $skipped += ([int]$counters.GetAttribute('notExecuted') + [int]$counters.GetAttribute('inconclusive'))
                $total += [int]$counters.GetAttribute('total')
                continue
            }
        }
        catch {
            Write-Warning "Unable to parse TRX '$trxPath': $($_.Exception.Message)"
            $invalid = $true
            continue
        }
        Write-Warning "Missing counters in TRX: $trxPath"
        $invalid = $true
    }

    [pscustomobject][ordered]@{
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
        Total = $total
        Invalid = $invalid
    }
}

function Write-BotNexusTestResult {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][pscustomobject]$Result,
        [Parameter(Mandatory)][string]$OutputPath
    )

    New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
    $jsonPath = Join-Path $OutputPath 'result.json'
    $Result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $jsonPath -Encoding utf8NoBOM
    return $jsonPath
}

function New-BotNexusMinimalTrx {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TrxPath,
        [Parameter(Mandatory)][string]$TestName,
        [Parameter(Mandatory)][int]$ExitCode
    )

    $outcome = if ($ExitCode -eq 0) { 'Passed' } else { 'Failed' }
    $counterPassed = if ($ExitCode -eq 0) { '1' } else { '0' }
    $counterFailed = if ($ExitCode -eq 0) { '0' } else { '1' }
    $escapedName = [Security.SecurityElement]::Escape($TestName)
    $escapedPath = [Security.SecurityElement]::Escape([IO.Path]::GetFileName($TrxPath))
    $trx = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <ResultSummary outcome="$outcome">
    <Counters total="1" executed="1" passed="$counterPassed" failed="$counterFailed" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
  </ResultSummary>
  <Results>
    <UnitTestResult testName="$escapedName" outcome="$outcome">
      <Output><StdOut>$escapedPath</StdOut></Output>
    </UnitTestResult>
  </Results>
</TestRun>
"@
    Set-Content -LiteralPath $TrxPath -Value $trx -Encoding utf8NoBOM
    return $TrxPath
}

Export-ModuleMember -Function Get-BotNexusTestArguments, Get-BotNexusDefaultTestEnvironment, New-BotNexusTestResult, Write-BotNexusTestResult, New-BotNexusMinimalTrx
