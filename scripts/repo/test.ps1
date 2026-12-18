<#
.SYNOPSIS
Runs one requested test scope through an explicit execution target.
.DESCRIPTION
Policy and workflows: docs/development/running-tests.md. Adapters own transport and
execution; this facade owns request identity and fail-closed result acceptance.
It never falls back to host execution and does not issue validation receipts.
.PARAMETER Scope
Unit projects, complete non-browser CORE, CORE plus non-browser E2E, independent
browser tests, a focused selection, or legacy full diagnostics.
.PARAMETER Target
Local, local-container (Docker/Podman), sandbox (Windows Sandbox), or remote-container.
.PARAMETER Project
Repository-relative focused test or build project.
.PARAMETER Filter
Focused VSTest filter; not a host-safety qualification.
.PARAMETER BuildOnly
Compile without executing tests.
.PARAMETER WorktreePath
Exact candidate source checkout.
.PARAMETER BaseRef
Git comparison base for the existing fingerprint.
.PARAMETER OutputPath
New evidence directory, outside source files.
.PARAMETER TimeoutSeconds
Bounded execution budget.
.PARAMETER ContainerEngine
Docker or Podman executable.
.PARAMETER ContainerConnection
Explicit dedicated Docker context or Podman connection; never the implicit default.
.PARAMETER ContainerImage
Toolchain image with .NET, PowerShell, Node and any required browser dependencies.
.PARAMETER SandboxToolchainPath
Prepared offline Windows tools/package feed under worktree artifacts/test-toolchains.
.PARAMETER CoreLane
Explicit windows/linux/provider CORE lane. Successful lane execution is not complete candidate validation.
.PARAMETER CoreLaneResultPath
Assemble the three required exact-candidate lane results without launching tests or provisioning resources.
.EXAMPLE
pwsh -File scripts/repo/test.ps1 -Scope core -Target local -BuildOnly
.OUTPUTS
A version 1 result.json and process exit code. Blocked/failed/partial runs are not receipts.
#>
[CmdletBinding()]
param(
    [ValidateSet('focused', 'unit', 'core', 'e2e', 'browser', 'full')][string]$Scope = 'core',
    [string]$Target = 'local-container',
    [string]$Project = '',
    [string]$Filter = '',
    [switch]$BuildOnly,
    [string]$WorktreePath = (Get-Location).Path,
    [string]$BaseRef = 'origin/main',
    [string]$OutputPath,
    [ValidateRange(30, 7200)][int]$TimeoutSeconds = 3600,
    [ValidateSet('docker', 'podman')][string]$ContainerEngine = 'podman',
    [string]$ContainerConnection,
    [string]$ContainerImage,
    [string]$SandboxToolchainPath,
    [ValidateSet('', 'windows', 'linux', 'provider')][string]$CoreLane = '',
    [string[]]$CoreLaneResultPath = @()
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = (git -C $WorktreePath rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Candidate must be a Git worktree.' }
Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1') -DisableNameChecking
$candidate = & (Join-Path $PSScriptRoot 'test-library/Get-WorktreeValidationFingerprint.ps1') -WorktreePath $repoRoot -BaseRef $BaseRef
$request = [pscustomobject]@{
    version = 1; runId = [guid]::NewGuid().ToString('N'); candidate = $candidate
    scope = $Scope; target = $Target; project = $Project.Replace('\', '/'); filter = $Filter; buildOnly = [bool]$BuildOnly
    coreLane = $CoreLane
}
if (-not $OutputPath) { $OutputPath = Join-Path $repoRoot "artifacts/testing/$($request.runId)" }
$OutputPath = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $OutputPath) { throw 'OutputPath must be new; stale evidence cannot be reused.' }
[IO.Directory]::CreateDirectory($OutputPath) | Out-Null
$result = Get-EmptyUnifiedTestResult $request
try {
    if ($CoreLaneResultPath.Count -gt 0) {
        foreach ($name in @('Target', 'Project', 'Filter', 'BuildOnly', 'CoreLane', 'ContainerEngine', 'ContainerConnection', 'ContainerImage', 'SandboxToolchainPath')) {
            if ($PSBoundParameters.ContainsKey($name)) { throw 'Matrix assembly cannot be combined with execution selection.' }
        }
        if ($Scope -cne 'core') { throw 'Capability matrix assembly is CORE only.' }
        $request.target = 'capability-matrix'
        $result.target = $request.target
        Invoke-CoreCapabilityMatrix -Paths $CoreLaneResultPath -Request $request -Result $result -Root $repoRoot -OutputPath $OutputPath
    }
    else {
        Assert-TestRequest -Scope $Scope -Target $Target -Project $request.project -Filter $Filter -BuildOnly:$BuildOnly -CoreLane $CoreLane
        $options = @{
            BaseRef = $BaseRef; ContainerEngine = $ContainerEngine; ContainerConnection = $ContainerConnection
            ContainerImage = $ContainerImage; SandboxToolchainPath = $SandboxToolchainPath
        }
        . (Get-TestAdapterPath -Target $Target)
        Invoke-TestAdapter -Request $request -Result $result -Root $repoRoot -OutputPath $OutputPath `
            -TimeoutSeconds $TimeoutSeconds -Options $options
    }
    Assert-UnifiedTestResult -Request $request -Result $result
    $after = & (Join-Path $PSScriptRoot 'test-library/Get-WorktreeValidationFingerprint.ps1') -WorktreePath $repoRoot -BaseRef $BaseRef
    if ($after.fingerprint -cne $candidate.fingerprint) { throw 'Candidate source changed during execution.' }
    $result.validationComplete = ($request.target -ceq 'capability-matrix')
    if ($CoreLane) {
        $result.evidenceHashes = @($result.evidence | Sort-Object -Unique | ForEach-Object {
            $relative = [IO.Path]::GetRelativePath($OutputPath, $_).Replace('\', '/')
            Assert-SourceSnapshotPath -Path $relative
            [pscustomobject]@{ path = $relative; sha256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant() }
        })
    }
}
catch [System.Management.Automation.PipelineStoppedException] {
    $result.status = 'cancelled'; $result.exitCode = 130; $result.completion.cancelled = $true
    $result.failureReason = 'Facade execution cancelled. Inspect provider recovery context before retrying.'
}
catch {
    $result.failureReason = $_.Exception.Message
    if ($result.status -eq 'completed') { $result.status = 'failed' }
    if ($result.exitCode -eq 0) { $result.exitCode = 1 }
    Write-Warning $result.failureReason
}
finally {
    $result | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $OutputPath 'result.json') -Encoding utf8NoBOM
}
Write-Information "$($result.status): $($result.tests.passed)/$($result.tests.failed)/$($result.tests.skipped); validationComplete=$($result.validationComplete); evidence=$OutputPath" -InformationAction Continue
exit $result.exitCode
