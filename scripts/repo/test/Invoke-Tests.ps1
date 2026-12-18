#requires -Version 7.0
<#
.SYNOPSIS
Runs BotNexus tests through a scope and environment facade.
.PARAMETER Scope
Test scope: focused, unit, integration, architecture, e2e, browser, or core (unit, integration, and architecture).
.PARAMETER Environment
Execution environment: local, local-container, remote-container, or sandbox.
.PARAMETER Project
Optional project or script target for focused runs.
.PARAMETER Filter
Optional dotnet test filter.
.PARAMETER WorktreePath
Repository or worktree to test.
.PARAMETER OutputPath
Directory that receives result.json and TRX artifacts.
.PARAMETER Configuration
Build configuration.
.PARAMETER NoBuild
Pass --no-build to dotnet test.
.OUTPUTS
System.Management.Automation.PSCustomObject. Standard test result with TRX paths.
#>
[CmdletBinding()]
param(
    [ValidateSet('focused', 'unit', 'integration', 'architecture', 'e2e', 'browser', 'core')]
    [string]$Scope = 'core',
    [Parameter(Mandatory)]
    [ValidateSet('local', 'local-container', 'remote-container', 'sandbox')]
    [string]$Environment,
    [string]$Project,
    [string]$Filter,
    [string]$WorktreePath = (Get-Location).Path,
    [string]$OutputPath,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (& git -C $WorktreePath rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($repoRoot)) {
    throw "WorktreePath is not inside a git repository: $WorktreePath"
}
$repoRoot = $repoRoot.Trim()

Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1')
Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ResultsDirectory '.' | Out-Null

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "artifacts/testing/$([Guid]::NewGuid().ToString('N'))"
}
$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if ((Test-Path -LiteralPath $OutputPath -PathType Leaf) -or
    ((Test-Path -LiteralPath $OutputPath) -and @(Get-ChildItem -LiteralPath $OutputPath -Force).Count -gt 0)) {
    throw "OutputPath must be a new or empty directory: $OutputPath"
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null

$adapterPath = Join-Path $PSScriptRoot 'test-adapters' $Environment.ToLowerInvariant() 'Adapter.ps1'
if (-not (Test-Path -LiteralPath $adapterPath -PathType Leaf)) {
    throw "No test adapter exists for environment '$Environment': $adapterPath"
}

$result = & $adapterPath `
    -Scope $Scope `
    -Environment $Environment `
    -Project $Project `
    -Filter $Filter `
    -WorktreePath $repoRoot `
    -OutputPath $OutputPath `
    -Configuration $Configuration `
    -NoBuild:$NoBuild

if ($null -eq $result) {
    throw "Test adapter '$Environment' returned no result."
}

Write-BotNexusTestResult -Result $result -OutputPath $OutputPath | Out-Null
$result | ConvertTo-Json -Depth 8
exit [int]$result.exitCode
