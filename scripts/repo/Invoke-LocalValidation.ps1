<#
.SYNOPSIS
Compatibility wrapper for isolated local-container validation.
.DESCRIPTION
Testing policy: docs/development/running-tests.md. Preserves the existing lock
wait/owner diagnostics, but never runs a platform suite on the host. Strict now
dispatches complete non-browser CORE; explicit full remains diagnostic.
No host-validation receipt is issued or reused.
.PARAMETER WorktreePath
Candidate worktree.
.PARAMETER BaseRef
Git comparison base.
.PARAMETER Mode
Legacy selection. Impacted/hook selection requires an explicit focused project and is blocked.
.PARAMETER LockWaitSeconds
Existing explicit lock-wait override.
.PARAMETER SkipOnLockContention
Preserves advisory lock skip only; skipped advisory execution is not validation.
.PARAMETER BuildTimeoutSeconds
Legacy phase budget. Positive values contribute to the bounded adapter budget.
.PARAMETER TestTimeoutSeconds
Legacy phase budget. Positive values contribute to the bounded adapter budget.
.PARAMETER Configuration
Debug configuration supported by the existing CORE runner.
.PARAMETER LockPath
Existing host-wide lock path.
.PARAMETER ContainerEngine
Docker or Podman.
.PARAMETER ContainerConnection
Explicit dedicated connection/context.
.PARAMETER ContainerImage
Container-owned toolchain image.
.PARAMETER Target
Explicit isolated execution technology; never the host.
.PARAMETER SandboxToolchainPath
Prepared offline Windows Sandbox tools and package feed.
.EXAMPLE
./Invoke-LocalValidation.ps1 -Mode strict -ContainerConnection test-machine -ContainerImage test-toolchain
.OUTPUTS
Versioned facade evidence and exit status. No receipts.
#>
[CmdletBinding()]
param(
    [string]$WorktreePath = (Get-Location).Path,
    [string]$BaseRef = 'origin/main',
    [ValidateSet('strict', 'impacted', 'full', 'playwright', 'hook')][string]$Mode = 'strict',
    [int]$LockWaitSeconds = -1,
    [switch]$SkipOnLockContention,
    [int]$BuildTimeoutSeconds = -1,
    [int]$TestTimeoutSeconds = -1,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [string]$LockPath = (Join-Path ([IO.Path]::GetTempPath()) 'botnexus-local-validation-global.lock'),
    [ValidateSet('docker', 'podman')][string]$ContainerEngine = 'podman',
    [string]$ContainerConnection = $env:BOTNEXUS_TEST_CONTAINER_CONNECTION,
    [string]$ContainerImage = $env:BOTNEXUS_TEST_CONTAINER_IMAGE,
    [ValidateSet('local-container', 'sandbox')][string]$Target = 'local-container',
    [string]$SandboxToolchainPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ValidationSteps.psm1') -Force
$waitSeconds = Get-BotNexusLockWaitSeconds -Mode $Mode -RequestedSeconds $LockWaitSeconds
$lock = Get-BotNexusValidationLock -TimeoutSeconds $waitSeconds -LockPath $LockPath
if (-not $lock.Acquired) {
    if ($SkipOnLockContention -and $Mode -eq 'hook') {
        Write-Information "Another validation held the lock; skipping this advisory run. This is not validation evidence." -InformationAction Continue
        exit 0
    }
    $ownerDetail = if ($null -ne $lock.Owner) { "PID $($lock.Owner.Pid) on $($lock.Owner.Machine), held since $($lock.Owner.AcquiredUtc)" } else { 'an unidentified process (no owner record)' }
    Write-Warning "Another local-container validation is still running after $($lock.WaitedSeconds)s: $($lock.Path) is held by $ownerDetail (owner state: $($lock.OwnerState))."
    exit 1
}
try {
    if ($Configuration -ne 'Debug') { throw 'The existing CORE completion runner supports Debug only. No configuration substitution.' }
    if ($Mode -in @('hook', 'impacted', 'playwright')) {
        throw 'Legacy subset selection is not a CORE gate. Use test.ps1 -Scope focused with an explicit project and isolated target.'
    }
    $budget = if ($BuildTimeoutSeconds -gt 0 -or $TestTimeoutSeconds -gt 0) {
        [Math]::Max(30, [Math]::Max(0, $BuildTimeoutSeconds) + [Math]::Max(0, $TestTimeoutSeconds))
    } else { 3600 }
    $scope = if ($Mode -eq 'full') { 'full' } else { 'core' }
    & (Join-Path $PSScriptRoot 'test.ps1') -Scope $scope -Target $Target -WorktreePath $WorktreePath `
        -BaseRef $BaseRef -ContainerEngine $ContainerEngine -ContainerConnection $ContainerConnection `
        -ContainerImage $ContainerImage -SandboxToolchainPath $SandboxToolchainPath -TimeoutSeconds $budget
    exit $LASTEXITCODE
}
finally {
    Remove-BotNexusValidationLock -Lock $lock
}
