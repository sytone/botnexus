<#
.SYNOPSIS
    Runs only the test projects affected by changes since a given git ref.

.DESCRIPTION
    Uses dotnet-affected (which leverages MSBuild's ProjectGraph) to determine
    which projects are transitively affected by changes. Only affected test
    projects are run, plus architecture and scenario tests as a safety net.

    This provides Test Impact Analysis (TIA) without requiring prior coverage
    data — it works on fresh worktrees and build agents from the first run.

    The shared test library restores the pinned dotnet-affected tool.

.PARAMETER From
    The git ref to diff against. Defaults to 'origin/main'.

.PARAMETER Configuration
    Build configuration. Defaults to 'Debug'.

.PARAMETER All
    If set, skips impact analysis and runs the full test suite.

.PARAMETER NoBuild
    If set, passes --no-build to dotnet test (use when already built).

.PARAMETER DryRun
    If set, prints which test projects would run without executing them.

.EXAMPLE
    # Run only tests affected by changes on the current branch
    .\scripts\repo\test-impacted.ps1

.EXAMPLE
    # Diff against a specific commit
    .\scripts\repo\test-impacted.ps1 -From "HEAD~3"

.EXAMPLE
    # See what would run without executing
    .\scripts\repo\test-impacted.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$From = 'origin/main',
    [string]$Configuration = 'Debug',
    [switch]$All,
    [switch]$NoBuild,
    [switch]$DryRun,

    # #2825: when set, each project emits a TRX here so the remote runner can parse real
    # counters. Omitted for local runs, which read pass/fail from the exit code alone.
    [string]$ResultsDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent
$slnxPath = Join-Path $repoRoot 'dirs.proj'
$firewallHelper = Join-Path $PSScriptRoot 'Ensure-TesthostFirewallRules.ps1'

# #2785: freshness guards for the two cached inputs this script consumes without ever
# having checked them - the compiled test assemblies (run with --no-build) and the base
# ref (used to compute the impacted set).
Import-Module (Join-Path $PSScriptRoot 'ValidationFreshness.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'test/test-library/ImpactedProjects.psm1')

function Invoke-FirewallAction {
    param(
        [string[]]$Projects,
        [ValidateSet('Ensure', 'Cleanup')]
        [string]$Action,
        [string]$LeasePath
    )

    try {
        & $firewallHelper -ProjectPath $Projects -Configuration $Configuration -Action $Action -LeasePath $LeasePath
    }
    catch {
        Write-Warning "Testhost firewall $($Action.ToLowerInvariant()) skipped: $($_.Exception.Message)"
    }
}

function Invoke-FullTestSuite {
    param([string[]]$Projects)

    $arguments = @('test', $slnxPath, '--nologo', '--tl:off', '-c', $Configuration)
    if ($NoBuild) { $arguments += '--no-build' }
    $leasePath = Join-Path ([IO.Path]::GetTempPath()) ("botnexus-fw-lease-{0}" -f [guid]::NewGuid().ToString('N'))
    $exitCode = 1
    try {
        Invoke-FirewallAction -Projects $Projects -Action Ensure -LeasePath $leasePath
        & dotnet @arguments | Out-Host
        $exitCode = $LASTEXITCODE
    }
    finally {
        Invoke-FirewallAction -Projects $Projects -Action Cleanup -LeasePath $leasePath
    }
    return $exitCode
}

function Assert-FreshOrExit {
    <#
        #2785 AC1/AC2/AC6: refuse to run an assembly older than the commit under validation.
        `dotnet test --no-build` does NOT fail when the assembly on disk predates the source;
        it silently runs the stale .dll and reports a verdict about code it never compiled.
        Observed live: 564 tests / 3 failed from a 15-minute-old assembly where a forced-clean
        run of the same commit gave 591 / 0. The false-green direction is the severe one.

        Called from BOTH the -All path and the impacted path, because AC2 requires the guard
        to cover EVERY project subsequently run with --no-build - and `-Mode full` reaches
        `dotnet test` through the -All branch, which would otherwise skip the check entirely.

        Exits rather than throwing so the caller bails before any firewall lease is acquired.
    #>
    param([string[]]$Projects)

    if (-not $NoBuild) { return }

    $commitTimeRaw = & git -C $repoRoot show -s --format=%cI HEAD 2>$null
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($commitTimeRaw)) {
        Write-Warning 'Could not read the HEAD commit timestamp; skipping the #2785 stale-assembly guard.'
        return
    }

    $commitTimeUtc = [DateTimeOffset]::Parse("$commitTimeRaw".Trim()).UtcDateTime
    $freshness = Assert-BotNexusTestAssemblyFreshness -ProjectPath $Projects -Configuration $Configuration -ReferenceTimeUtc $commitTimeUtc
    if (-not $freshness.IsFresh) {
        Write-Host ""
        Write-Host $freshness.Message -ForegroundColor Red
        exit 1
    }
    Write-Host $freshness.Message -ForegroundColor DarkGray
}

# Enumerate every test project for -All.
# #2842: discovered from disk to match tests/dirs.proj rather than maintaining a second project list,
# which was a second hand-maintained spelling of the same set.
function Get-AllSolutionTestProjects {
    return @(Get-ChildItem -Path (Join-Path $repoRoot 'tests') -Filter '*.Tests.csproj' -Recurse -File |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
        Select-Object -ExpandProperty FullName |
        Sort-Object)
}

if ($All) {
    Write-Host "Running full test suite (--All specified)" -ForegroundColor Cyan
    $allProjects = Get-AllSolutionTestProjects
    Assert-FreshOrExit -Projects $allProjects
    $exitCode = Invoke-FullTestSuite -Projects $allProjects
    exit $exitCode
}

$testsRoot = Join-Path $repoRoot 'tests'
$projectsToTest = @(Get-BotNexusImpactedTestProjects -WorktreePath $repoRoot -From $From |
    ForEach-Object { [IO.Path]::GetFullPath($_, $testsRoot) })
Write-Host "`nTest projects to run ($($projectsToTest.Count), including safety nets):" -ForegroundColor Cyan
foreach ($projectPath in $projectsToTest) {
    Write-Host "  - $([IO.Path]::GetFileNameWithoutExtension($projectPath))" -ForegroundColor DarkGray
}

if ($DryRun) {
    Write-Host "`n[DRY RUN] Would run $($projectsToTest.Count) test projects." -ForegroundColor Yellow
    exit 0
}

# Run tests
Write-Host ""
$buildFlag = if ($NoBuild) { '--no-build' } else { '--no-restore' }
$leasePath = Join-Path ([IO.Path]::GetTempPath()) ("botnexus-fw-lease-{0}" -f [guid]::NewGuid().ToString('N'))
$failed = $false

# #2785 AC1/AC2/AC6 - see Assert-FreshOrExit. Deliberately BEFORE the try below: bailing
# here must not trigger firewall cleanup for a lease that was never acquired.
Assert-FreshOrExit -Projects $projectsToTest

try {
    Invoke-FirewallAction -Projects $projectsToTest -Action Ensure -LeasePath $leasePath
    foreach ($proj in $projectsToTest) {
        $name = [IO.Path]::GetFileNameWithoutExtension($proj)
        Write-Host "Testing: $name" -ForegroundColor White
        # #2825: emit a TRX per project when a results directory is supplied. Without a
        # logger the runner's Get-RunnerTestResult finds no TRX and reports zeroed counters
        # with failureReason 'missing-test-results' even for a suite that visibly ran and
        # passed - a gate that cannot report what it executed is not a gate.
        $loggerArgs = @()
        if (-not [string]::IsNullOrWhiteSpace($ResultsDirectory)) {
            $loggerArgs = @('--logger', "trx;LogFilePrefix=$name", '--results-directory', $ResultsDirectory)
        }
        dotnet test $proj --nologo --tl:off -c $Configuration $buildFlag @loggerArgs
        if ($LASTEXITCODE -ne 0) { $failed = $true }
    }
}
finally {
    Invoke-FirewallAction -Projects $projectsToTest -Action Cleanup -LeasePath $leasePath
}

if ($failed) {
    Write-Host "`nSome tests failed." -ForegroundColor Red
    exit 1
}
else {
    Write-Host "`nAll impacted tests passed." -ForegroundColor Green
    exit 0
}
