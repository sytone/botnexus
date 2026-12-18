<#
.SYNOPSIS
Runs BotNexus tests through the existing Azure Container Apps validation path.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scope,
    [Parameter(Mandatory)][string]$Environment,
    [string]$Project,
    [string]$ProjectsFile,
    [string]$Filter,
    [Parameter(Mandatory)][string]$WorktreePath,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Scope -ne 'browser' -or $Project -or $ProjectsFile -or $Filter -or $NoBuild -or $Configuration -ne 'Debug') {
    throw 'The Azure runner currently maps only unfiltered browser scope exactly. Its legacy CORE mode also includes scenarios; use the existing Azure validation entry point for that gate.'
}

$remoteScript = Join-Path $WorktreePath 'scripts/repo/Invoke-AzureBuildTest.ps1'
if (-not (Test-Path -LiteralPath $remoteScript -PathType Leaf)) {
    throw "Remote test adapter cannot find $remoteScript"
}

$artifactPath = Join-Path $OutputPath 'azure'
$exitCode = 1
try {
    & $remoteScript -Mode playwright -WorktreePath $WorktreePath -OutputPath $artifactPath | Out-Host
    $exitCode = 0
}
catch {
    Write-Warning "Azure test run failed: $($_.Exception.Message)"
}
$trxPaths = @(Get-ChildItem -LiteralPath $artifactPath -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -ValidationComplete ($exitCode -eq 0)
