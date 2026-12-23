#requires -Version 7.0
<#
.SYNOPSIS
Runs every tracked or new scripts/**/*.Tests.ps1 file and records one TRX result per file.
.DESCRIPTION
Script tests mix Pester suites with plain scripts that signal failure only through their exit
code. Invoke-Pester treats a plain script's exit code as success, so each file runs in its own
pwsh process: files that declare Describe blocks run through Pester 5, the rest run directly.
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
$failed = 0
Push-Location -LiteralPath $RepositoryRoot
try {
    $index = 0
    foreach ($relative in $files) {
        $index++
        $path = Join-Path $RepositoryRoot $relative
        $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$null, [ref]$null)
        $isPester = $null -ne $ast.Find({
                param($node)
                $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Describe'
            }, $true)
        $stem = '{0:d3}-{1}' -f $index, [IO.Path]::GetFileNameWithoutExtension($relative)
        $logPath = Join-Path $ResultsDirectory "$stem.log"
        if ($isPester) { & pwsh -NoProfile -File $runnerPath -Path $path *> $logPath }
        else { & pwsh -NoProfile -File $path *> $logPath }
        $exitCode = $LASTEXITCODE
        if ($exitCode -ne 0) { $failed++ }
        Write-Host ("{0} {1}" -f $(if ($exitCode -eq 0) { 'PASS' } else { "FAIL ($exitCode)" }), $relative)
        New-BotNexusMinimalTrx -TrxPath (Join-Path $ResultsDirectory "$stem.trx") -TestName $relative -ExitCode $exitCode | Out-Null
    }
}
finally {
    Pop-Location
    Remove-Item -LiteralPath $runnerPath -Force -ErrorAction SilentlyContinue
}
exit [int]($failed -gt 0)
