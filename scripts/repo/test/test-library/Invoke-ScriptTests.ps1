#requires -Version 7.0
<#
.SYNOPSIS
Runs every tracked or new scripts/**/*.Tests.ps1 file and records one TRX result per file.
.DESCRIPTION
Script tests mix Pester suites with plain scripts that signal failure only through their exit
code. Invoke-Pester treats a plain script's exit code as success, so each file runs in its own
pwsh process, in parallel: files that declare Describe blocks run through Pester 5, the rest run directly.
A file passes only when its process exits zero.
.PARAMETER RepositoryRoot
Repository or worktree root whose scripts folder is searched.
.PARAMETER ResultsDirectory
Directory that receives one TRX and one log per script test file.
.EXAMPLE
./Invoke-ScriptTests.ps1 -RepositoryRoot . -ResultsDirectory artifacts/pester
Runs all script tests in the current checkout. Normally reached through Invoke-Tests.ps1 -Scope pester.
.OUTPUTS
None. Exits 1 when any script test file fails.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RepositoryRoot,
    [Parameter(Mandatory)][string]$ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'Testing.psm1')

# Untracked files are included so a new test runs before it is committed.
$listed = & git -C $RepositoryRoot ls-files -z --cached --others --exclude-standard -- 'scripts/*.Tests.ps1'
if ($LASTEXITCODE -ne 0) { throw "Unable to list script tests under $RepositoryRoot." }
$files = @(($listed -join '').Split([char]0, [StringSplitOptions]::RemoveEmptyEntries) |
    Sort-Object -Unique |
    Where-Object { Test-Path -LiteralPath (Join-Path $RepositoryRoot $_) -PathType Leaf })
if ($files.Count -eq 0) { throw "No scripts/**/*.Tests.ps1 files were found under $RepositoryRoot." }

$pesterRunner = @'
param([string]$Path)
Import-Module Pester -MinimumVersion 5.0 -MaximumVersion 5.99
$result = Invoke-Pester -Path $Path -PassThru -Output Detailed
if ($result.Result -ne 'Passed' -or $result.FailedCount -gt 0 -or $result.FailedContainersCount -gt 0 -or $result.PassedCount -eq 0) { exit 1 }
'@

New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
$runnerPath = Join-Path $ResultsDirectory 'pester-runner.ps1'
Set-Content -LiteralPath $runnerPath -Value $pesterRunner -Encoding utf8NoBOM
# Files are independent processes, so they run concurrently; numbering is fixed first so
# result names stay stable whatever order the files finish in.
$index = 0
$jobs = foreach ($relative in $files) {
    $index++
    [pscustomobject]@{ Relative = $relative; Stem = '{0:d3}-{1}' -f $index, [IO.Path]::GetFileNameWithoutExtension($relative) }
}
$results = $jobs | ForEach-Object -ThrottleLimit ([Environment]::ProcessorCount) -Parallel {
    Set-Location -LiteralPath $using:RepositoryRoot
    $path = Join-Path $using:RepositoryRoot $_.Relative
    $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
    $isPester = $null -ne $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Describe'
        }, $true)
    $logPath = Join-Path $using:ResultsDirectory "$($_.Stem).log"
    if ($isPester) { & pwsh -NoProfile -File $using:runnerPath -Path $path *> $logPath }
    else { & pwsh -NoProfile -File $path *> $logPath }
    [pscustomobject]@{ Relative = $_.Relative; Stem = $_.Stem; ExitCode = $LASTEXITCODE }
}
Remove-Item -LiteralPath $runnerPath -Force -ErrorAction SilentlyContinue

$failed = 0
foreach ($result in $results | Sort-Object Stem) {
    if ($result.ExitCode -ne 0) { $failed++ }
    Write-Host ("{0} {1}" -f $(if ($result.ExitCode -eq 0) { 'PASS' } else { "FAIL ($($result.ExitCode))" }), $result.Relative)
    New-BotNexusMinimalTrx -TrxPath (Join-Path $ResultsDirectory "$($result.Stem).trx") -TestName $result.Relative -ExitCode $result.ExitCode | Out-Null
}
exit [int]($failed -gt 0)
