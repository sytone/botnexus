<#
.SYNOPSIS
Runs BotNexus tests on the local host.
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
$PSNativeCommandUseErrorActionPreference = $false

$trxDirectory = Join-Path $OutputPath 'trx'
New-Item -ItemType Directory -Path $trxDirectory -Force | Out-Null
$logPath = Join-Path $OutputPath 'test.log'
Push-Location -LiteralPath $WorktreePath
try {
    if ($Scope -eq 'focused' -and [IO.Path]::GetExtension($Project) -eq '.ps1') {
        if ($Filter -or $NoBuild) { throw '-Filter and -NoBuild are not supported for PowerShell fixtures.' }
        $scriptPath = [IO.Path]::GetFullPath($Project, $WorktreePath)
        if (-not (Test-Path -LiteralPath $scriptPath -PathType Leaf)) {
            throw "Focused PowerShell fixture not found: $Project"
        }
        & pwsh -NoProfile -File $scriptPath *>&1 | Tee-Object -LiteralPath $logPath | Out-Host
        $exitCode = $LASTEXITCODE
        $minimalTrx = Join-Path $trxDirectory ("{0}.trx" -f [IO.Path]::GetFileNameWithoutExtension($Project))
        New-BotNexusMinimalTrx -TrxPath $minimalTrx -TestName $Project -ExitCode $exitCode | Out-Null
    }
    else {
        $arguments = Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ProjectsFile $ProjectsFile `
            -ResultsDirectory $trxDirectory -Configuration $Configuration -NoBuild:$NoBuild
        & dotnet @arguments *>&1 | Tee-Object -LiteralPath $logPath | Out-Host
        $exitCode = $LASTEXITCODE
    }
}
finally {
    Pop-Location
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
