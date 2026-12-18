<#
.SYNOPSIS
Runs BotNexus tests in an ephemeral local container.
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
$docker = Get-Command docker -ErrorAction SilentlyContinue
if ($null -eq $docker) {
    return New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode 127 `
        -OutputPath $OutputPath -ValidationComplete $false
}

$repoMount = "${WorktreePath}:/src"
$dotnetArguments = @('test', 'dirs.proj', '--nologo', '--tl:off', '-c', $Configuration,
    '--logger', 'trx', '--results-directory', '/src/artifacts/testing/container-trx')
if ($Scope -eq 'core') {
    $dotnetArguments += @('--filter', 'FullyQualifiedName!~BotNexus.Integration.E2E&FullyQualifiedName!~BotNexus.E2E')
}
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $dotnetArguments += @('--filter', $Filter)
}
if ($NoBuild) {
    $dotnetArguments += '--no-build'
}

& docker run --rm -v $repoMount -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet @dotnetArguments
$exitCode = $LASTEXITCODE
$trxDirectory = Join-Path $WorktreePath 'artifacts/testing/container-trx'
$trxPaths = @(Get-ChildItem -LiteralPath $trxDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -ValidationComplete ($exitCode -eq 0)
