<#
.SYNOPSIS
Runs BotNexus tests on the local host.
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

$trxDirectory = Join-Path $OutputPath 'trx'
New-Item -ItemType Directory -Path $trxDirectory -Force | Out-Null
$logPath = Join-Path $OutputPath 'test.log'
$arguments = @()

if ($Scope -eq 'focused' -and -not [string]::IsNullOrWhiteSpace($Project) -and [IO.Path]::GetExtension($Project) -eq '.ps1') {
    $scriptPath = if ([IO.Path]::IsPathRooted($Project)) { $Project } else { Join-Path $WorktreePath $Project }
    if (-not (Test-Path -LiteralPath $scriptPath -PathType Leaf)) {
        throw "Focused PowerShell fixture not found: $Project"
    }
    & pwsh -NoProfile -File $scriptPath *>&1 | Tee-Object -LiteralPath $logPath
    $exitCode = $LASTEXITCODE
    $minimalTrx = Join-Path $trxDirectory ("{0}.trx" -f [IO.Path]::GetFileNameWithoutExtension($Project))
    New-BotNexusMinimalTrx -TrxPath $minimalTrx -TestName $Project -ExitCode ([int]$exitCode) | Out-Null
}
else {
    $target = if ([string]::IsNullOrWhiteSpace($Project)) {
        Join-Path $WorktreePath 'dirs.proj'
    }
    elseif ([IO.Path]::IsPathRooted($Project)) {
        $Project
    }
    else {
        Join-Path $WorktreePath $Project
    }

    $arguments = @('test', $target, '--nologo', '--tl:off', '-c', $Configuration)
    $arguments += @('--logger', 'trx', '--results-directory', $trxDirectory)
    if ($NoBuild) {
        $arguments += '--no-build'
    }
    if (-not [string]::IsNullOrWhiteSpace($Filter)) {
        $arguments += @('--filter', $Filter)
    }
    elseif ($Scope -eq 'core') {
        $arguments += @('--filter', 'FullyQualifiedName!~BotNexus.Integration.E2E&FullyQualifiedName!~BotNexus.E2E')
    }

    Push-Location $WorktreePath
    try {
        & dotnet @arguments *>&1 | Tee-Object -LiteralPath $logPath
        $exitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}

$trxPaths = @(Get-ChildItem -LiteralPath $trxDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult `
    -Scope $Scope `
    -Environment $Environment `
    -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath `
    -TrxPaths $trxPaths `
    -LogPath $logPath `
    -ValidationComplete ($exitCode -eq 0)
