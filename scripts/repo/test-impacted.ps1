<#
.SYNOPSIS
Previews legacy impacted selection without executing tests.
.DESCRIPTION
Testing policy: docs/development/running-tests.md. Execution moved behind target
adapters; this compatibility path is dry-run only. Use test.ps1 for execution.
.PARAMETER From
Git comparison base.
.PARAMETER Configuration
Build configuration used in impact analysis.
.PARAMETER All
Preview every test project.
.PARAMETER NoBuild
Retained dry-run compatibility parameter.
.PARAMETER DryRun
Required preview-only selection.
.PARAMETER ResultsDirectory
Rejected for previews; result evidence requires target execution.
.EXAMPLE
./test-impacted.ps1 -DryRun
.OUTPUTS
Project preview and exit status, never test or validation evidence.
#>
[CmdletBinding()]
param(
    [string]$From = 'origin/main',
    [string]$Configuration = 'Debug',
    [switch]$All,
    [switch]$NoBuild,
    [switch]$DryRun,
    [string]$ResultsDirectory
)
$ErrorActionPreference = 'Stop'
if (-not $DryRun -or $ResultsDirectory) { throw 'Use test.ps1 with explicit scope/target for test execution. This path supports -DryRun only.' }
& (Join-Path $PSScriptRoot 'test-adapters/LegacyImpacted.ps1') -From $From -Configuration $Configuration -All:$All -NoBuild:$NoBuild -DryRun
exit $LASTEXITCODE
