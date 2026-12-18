<#
.SYNOPSIS
Delegates scoped execution to an explicitly configured Windows Sandbox launcher.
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

if (-not $IsWindows) { throw 'Windows Sandbox is only available on Windows.' }

$launcher = $env:BOTNEXUS_SANDBOX_TEST_COMMAND
if (-not $launcher -or [IO.Path]::GetExtension($launcher) -ne '.ps1' -or
    -not (Test-Path -LiteralPath $launcher -PathType Leaf)) {
    throw 'Set BOTNEXUS_SANDBOX_TEST_COMMAND to the path of a Windows Sandbox launcher script.'
}

$PSNativeCommandUseErrorActionPreference = $false
$logPath = Join-Path $OutputPath 'test.log'
$arguments = @('-Scope', $Scope, '-WorktreePath', $WorktreePath, '-OutputPath', $OutputPath, '-Configuration', $Configuration)
if ($Project) { $arguments += @('-Project', $Project) }
if ($ProjectsFile) { $arguments += @('-ProjectsFile', $ProjectsFile) }
if ($Filter) { $arguments += @('-Filter', $Filter) }
if ($NoBuild) { $arguments += '-NoBuild' }
& pwsh -NoProfile -File $launcher @arguments *>&1 |
    Tee-Object -LiteralPath $logPath | Out-Host
$exitCode = $LASTEXITCODE
$trxPaths = @(Get-ChildItem -LiteralPath $OutputPath -Filter '*.trx' -Recurse -File |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -LogPath $logPath -ValidationComplete ($exitCode -eq 0)
