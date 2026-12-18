<#
.SYNOPSIS
Runs BotNexus tests through the existing Azure Container Apps validation path.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('focused', 'core', 'full')][string]$Scope,
    [Parameter(Mandatory)][string]$Environment,
    [string]$Project,
    [string]$Filter,
    [Parameter(Mandatory)][string]$WorktreePath,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $WorktreePath 'scripts/repo/test-library/Testing.psm1') -Force
$remoteScript = Join-Path $WorktreePath 'scripts/repo/Invoke-AzureBuildTest.ps1'
if (-not (Test-Path -LiteralPath $remoteScript -PathType Leaf)) {
    throw "Remote test adapter cannot find $remoteScript"
}

$mode = if ($Scope -eq 'full') { 'full' } else { 'core' }
& $remoteScript -Mode $mode -WorktreePath $WorktreePath -OutputPath $OutputPath
$exitCode = $LASTEXITCODE

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -ValidationComplete ($exitCode -eq 0)
