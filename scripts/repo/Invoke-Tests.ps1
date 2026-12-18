<#
.SYNOPSIS
Runs BotNexus tests through a scope and environment facade.
.PARAMETER Scope
Test scope: focused, core, or full.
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
    [ValidateSet('focused', 'core', 'full')]
    [string]$Scope = 'core',
    [ValidateSet('local', 'local-container', 'remote-container', 'sandbox')]
    [string]$Environment = 'local',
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

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "artifacts/testing/$([Guid]::NewGuid().ToString('N'))"
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null

$adapterPath = Join-Path $repoRoot "tests/test-adapters/$Environment/Adapter.ps1"
if (-not (Test-Path -LiteralPath $adapterPath -PathType Leaf)) {
    throw "No test adapter exists for environment '$Environment': $adapterPath"
}

Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1') -Force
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
