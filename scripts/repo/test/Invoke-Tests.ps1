#requires -Version 7.0
<#
.SYNOPSIS
Runs BotNexus tests through a scope and environment facade.
.PARAMETER Scope
Test scope. See the Running tests guide for scope and environment selection.
.PARAMETER Environment
Execution environment: local, local-container, remote-container, or sandbox. When omitted, pester,
ci-core, and focused runs of a tests/unit project use local; every other run uses local-container.
.PARAMETER Project
Optional project or script target for focused runs.
.PARAMETER Filter
Optional dotnet test filter.
.PARAMETER From
Comparison ref for impacted scope. Defaults to origin/main; selection uses its merge-base with HEAD.
.PARAMETER WorktreePath
Repository or worktree to test.
.PARAMETER OutputPath
Directory that receives result.json and TRX artifacts.
.PARAMETER Configuration
Build configuration.
.PARAMETER NoBuild
Pass --no-build to dotnet test.
.PARAMETER CompletionPath
Completion receipt path required by the ci-core scope.
.PARAMETER CollectCoverage
Collect coverage in the ci-core scope.
.OUTPUTS
System.Management.Automation.PSCustomObject. Standard test result with TRX paths.
#>
[CmdletBinding()]
param(
    [ValidateSet('focused', 'impacted', 'unit', 'integration', 'architecture', 'e2e', 'browser', 'core', 'ci-core', 'pester')]
    [string]$Scope = 'core',
    [Parameter()]
    [ValidateSet('local', 'local-container', 'remote-container', 'sandbox')]
    [string]$Environment,
    [string]$Project,
    [string]$Filter,
    [ValidateNotNullOrEmpty()][string]$From = 'origin/main',
    [string]$WorktreePath = (Get-Location).Path,
    [string]$OutputPath,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$NoBuild,
    [string]$CompletionPath,
    [switch]$CollectCoverage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (& git -C $WorktreePath rev-parse --show-toplevel 2>$null)
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($repoRoot)) {
    throw "WorktreePath is not inside a git repository: $WorktreePath"
}
$repoRoot = $repoRoot.Trim()

Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1')

if (-not $Environment) {
    $Environment = Get-BotNexusDefaultTestEnvironment -Scope $Scope -Project $Project
}

if ($Scope -ne 'impacted' -and $PSBoundParameters.ContainsKey('From')) {
    throw '-From can only be used with impacted scope.'
}
if ($Scope -eq 'impacted' -and $Environment -eq 'remote-container') {
    throw 'The qualified Azure runner does not accept a resolved project list and cannot run impacted scope through this command.'
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot "artifacts/testing/$([Guid]::NewGuid().ToString('N'))"
}
$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if ((Test-Path -LiteralPath $OutputPath -PathType Leaf) -or
    ((Test-Path -LiteralPath $OutputPath) -and @(Get-ChildItem -LiteralPath $OutputPath -Force).Count -gt 0)) {
    throw "OutputPath must be a new or empty directory: $OutputPath"
}
if ($Scope -eq 'ci-core') {
    if ($Environment -ne 'local' -or !$NoBuild -or $Configuration -ne 'Debug' -or $Project -or $Filter -or !$CompletionPath) {
        throw 'ci-core requires a prebuilt Debug checkout on the dedicated CI runner, -Environment local, -NoBuild, and -CompletionPath. It does not accept -Project or -Filter.'
    }
    $CompletionPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CompletionPath)
    Push-Location -LiteralPath $repoRoot
    try {
        & (Join-Path $PSScriptRoot 'test-library/Invoke-CiCore.ps1') `
            -ResultsDirectory $OutputPath -CompletionPath $CompletionPath -CollectCoverage:$CollectCoverage | Out-Host
        $exitCode = $LASTEXITCODE
        # Always judge the run, even after a red test process: a crashed fixture or missing TRX
        # can exit 0, and the contract's failure reason is the more useful diagnostic (#3602).
        & (Join-Path $PSScriptRoot 'test-library/Assert-TestResultContract.ps1') `
            -ResultsDirectory $OutputPath -CompletionPath $CompletionPath -MinimumTotal 12000 `
            -SummaryPath (Join-Path $OutputPath 'contract.json') | Out-Host
        if ($LASTEXITCODE -ne 0 -and $exitCode -eq 0) { $exitCode = $LASTEXITCODE }
    }
    finally { Pop-Location }
    $trxPaths = @(Get-ChildItem -LiteralPath $OutputPath -Filter '*.trx' -Recurse -File | Select-Object -ExpandProperty FullName)
    $result = New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode $exitCode `
        -OutputPath $OutputPath -TrxPaths $trxPaths -LogPath (Join-Path $OutputPath 'core-test-process.log') `
        -ValidationComplete ($exitCode -eq 0)
    Write-BotNexusTestResult -Result $result -OutputPath $OutputPath | Out-Null
    $result | ConvertTo-Json -Depth 8
    exit [int]$result.exitCode
}
if ($CompletionPath -or $CollectCoverage) {
    throw '-CompletionPath and -CollectCoverage are only supported by ci-core.'
}
if ($Scope -eq 'pester') {
    if ($Environment -ne 'local' -or $Project -or $Filter) {
        throw 'pester runs scripts/**/*.Tests.ps1 with -Environment local and does not accept -Project or -Filter.'
    }
    $trxPaths = @(& (Join-Path $PSScriptRoot 'test-library/Invoke-ScriptTests.ps1') `
            -RepositoryRoot $repoRoot -ResultsDirectory $OutputPath)
    $failedFiles = @($trxPaths | Where-Object { ([xml](Get-Content -LiteralPath $_ -Raw)).TestRun.ResultSummary.outcome -ne 'Passed' })
    $exitCode = if ($failedFiles.Count -eq 0) { 0 } else { 1 }
    $result = New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode $exitCode `
        -OutputPath $OutputPath -TrxPaths $trxPaths -ValidationComplete ($exitCode -eq 0)
    Write-BotNexusTestResult -Result $result -OutputPath $OutputPath | Out-Null
    $result | ConvertTo-Json -Depth 8
    exit [int]$result.exitCode
}
$adapterPath = Join-Path $PSScriptRoot 'test-adapters' $Environment.ToLowerInvariant() 'Adapter.ps1'
if (-not (Test-Path -LiteralPath $adapterPath -PathType Leaf)) {
    throw "No test adapter exists for environment '$Environment': $adapterPath"
}

$projectsFile = if ($Scope -eq 'impacted') { Join-Path $OutputPath 'projects.txt' }
Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ProjectsFile $projectsFile -ResultsDirectory '.' | Out-Null
if ($projectsFile) {
    Import-Module (Join-Path $PSScriptRoot 'test-library/ImpactedProjects.psm1')
    $projects = @(Get-BotNexusImpactedTestProjects -WorktreePath $repoRoot -From $From)
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
if ($projectsFile) {
    Set-Content -LiteralPath $projectsFile -Value ($projects -join "`n") -NoNewline -Encoding utf8NoBOM
}

$result = & $adapterPath `
    -Scope $Scope `
    -Environment $Environment `
    -Project $Project `
    -ProjectsFile $projectsFile `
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
