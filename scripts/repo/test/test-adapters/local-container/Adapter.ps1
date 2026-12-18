<#
.SYNOPSIS
Runs BotNexus tests in an ephemeral local container.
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

if ($Project) {
    $projectPath = [IO.Path]::GetFullPath($Project, $WorktreePath)
    $Project = [IO.Path]::GetRelativePath($WorktreePath, $projectPath).Replace('\', '/')
    if ($Project -like '../*' -or [IO.Path]::IsPathRooted($Project) -or [IO.Path]::GetExtension($Project) -ne '.csproj') {
        throw 'Local-container focused runs require a .csproj inside the worktree.'
    }
}

$docker = Get-Command docker -CommandType Application -ErrorAction SilentlyContinue
if (-not $docker) { throw 'The local-container adapter requires Docker.' }
$containerProjectsFile = if ($ProjectsFile) { "/results/$([IO.Path]::GetFileName($ProjectsFile))" }
$dotnetArguments = Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ProjectsFile $containerProjectsFile `
    -ResultsDirectory '/results/trx' -Configuration $Configuration -NoBuild:$NoBuild
$logPath = Join-Path $OutputPath 'test.log'
& $docker run --rm -v "${WorktreePath}:/src" -v "${OutputPath}:/results" `
    -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet @dotnetArguments *>&1 |
    Tee-Object -LiteralPath $logPath | Out-Host
$exitCode = $LASTEXITCODE
$trxDirectory = Join-Path $OutputPath 'trx'
$trxPaths = @(Get-ChildItem -LiteralPath $trxDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -LogPath $logPath -ValidationComplete ($exitCode -eq 0)
