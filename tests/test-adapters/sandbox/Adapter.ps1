<#
.SYNOPSIS
Runs an explicitly configured test command inside Windows Sandbox.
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
if (-not $IsWindows) {
    return New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode 125 `
        -OutputPath $OutputPath -ValidationComplete $false
}

$sandboxCommand = $env:BOTNEXUS_SANDBOX_TEST_COMMAND
if ([string]::IsNullOrWhiteSpace($sandboxCommand)) {
    return New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode 125 `
        -OutputPath $OutputPath -ValidationComplete $false
}

& ([scriptblock]::Create($sandboxCommand))
$exitCode = $LASTEXITCODE

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -ValidationComplete ($exitCode -eq 0)
