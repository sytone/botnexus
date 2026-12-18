Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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

    foreach ($trxPath in @($TrxPaths)) {
        if (-not (Test-Path -LiteralPath $trxPath -PathType Leaf)) {
            continue
        }

        try {
            [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
            $counters = $trx.TestRun.ResultSummary.Counters
            if ($null -ne $counters) {
                $passed += [int]$counters.passed
                $failed += [int]$counters.failed
                $skipped += ([int]$counters.notExecuted + [int]$counters.inconclusive)
                $total += [int]$counters.total
                continue
            }
        }
        catch {
            Write-Verbose "Unable to parse TRX: $trxPath"
        }
    }

    [pscustomobject][ordered]@{
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
        Total = $total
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

Export-ModuleMember -Function New-BotNexusTestResult, Get-BotNexusTrxCounts, Write-BotNexusTestResult, New-BotNexusMinimalTrx
