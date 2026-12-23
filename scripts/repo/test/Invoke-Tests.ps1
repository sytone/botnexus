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
.PARAMETER CollectCoverage
Collect coverage in the ci-core scope.
.OUTPUTS
System.String. The result JSON, also written to result.json in the output directory. Every scope's
TRX is judged by the fail-closed contract in test-library/RunnerResult.ps1; the exit code is the verdict.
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
$minimumTotal = 0
if ($Scope -eq 'ci-core') {
    if ($Environment -ne 'local' -or !$NoBuild -or $Configuration -ne 'Debug' -or $Project -or $Filter) {
        throw 'ci-core requires a prebuilt Debug checkout on the CI runner, -Environment local, and -NoBuild. It does not accept -Project or -Filter.'
    }
    # A collapsed run is invisible to a pass/fail check, so CI also requires a plausible total.
    $minimumTotal = 12000
    Push-Location -LiteralPath $repoRoot
    try {
        & (Join-Path $PSScriptRoot 'test-library/Invoke-CiCore.ps1') `
            -ResultsDirectory $OutputPath -CollectCoverage:$CollectCoverage | Out-Host
        $exitCode = $LASTEXITCODE
    }
    finally { Pop-Location }
}
elseif ($CollectCoverage) {
    throw '-CollectCoverage is only supported by ci-core.'
}
elseif ($Scope -eq 'pester') {
    if ($Environment -ne 'local' -or $Project -or $Filter) {
        throw 'pester runs scripts/**/*.Tests.ps1 with -Environment local and does not accept -Project or -Filter.'
    }
    & (Join-Path $PSScriptRoot 'test-library/Invoke-ScriptTests.ps1') -RepositoryRoot $repoRoot -ResultsDirectory $OutputPath | Out-Host
    $exitCode = $LASTEXITCODE
}
else {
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

    # Adapters run the tests, leave TRX and test.log under OutputPath, and exit with the runner's code.
    & $adapterPath -Scope $Scope -Environment $Environment -Project $Project -ProjectsFile $projectsFile `
        -Filter $Filter -WorktreePath $repoRoot -OutputPath $OutputPath -Configuration $Configuration -NoBuild:$NoBuild
    $exitCode = $LASTEXITCODE
}

# One verdict for every scope: a zero exit only stands when the TRX prove a complete, passing run.
. (Join-Path $PSScriptRoot 'test-library/RunnerResult.ps1')
$trxPaths = @(Get-ChildItem -LiteralPath $OutputPath -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)
$verdict = Get-RunnerTestResult -TrxPaths $trxPaths -MinimumTotal $minimumTotal
if ($exitCode -eq 0 -and -not $verdict.isComplete) {
    Write-Warning "The runner exited successfully but its results were rejected: $($verdict.failureReason)."
    $exitCode = 1
}
$logPath = Join-Path $OutputPath 'test.log'
$json = [ordered]@{
    version = 1
    scope = $Scope
    environment = $Environment
    exitCode = [int]$exitCode
    failureReason = $verdict.failureReason
    passed = $verdict.passed
    failed = $verdict.failed
    skipped = $verdict.skipped
    total = $verdict.total
    outputPath = $OutputPath
    trxPaths = $trxPaths
    logPath = if (Test-Path -LiteralPath $logPath -PathType Leaf) { $logPath } else { $null }
} | ConvertTo-Json -Depth 4
Set-Content -LiteralPath (Join-Path $OutputPath 'result.json') -Value $json -Encoding utf8NoBOM
$json
exit [int]$exitCode