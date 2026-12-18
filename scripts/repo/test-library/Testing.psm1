Set-StrictMode -Version Latest

Import-Module (Join-Path $PSScriptRoot 'SourceSnapshot.psm1') -DisableNameChecking
. (Join-Path $PSScriptRoot 'TestScope.ps1')
. (Join-Path $PSScriptRoot '../../../infra/buildtest/runner/RunnerTimeout.ps1')
. (Join-Path $PSScriptRoot '../../../infra/buildtest/runner/RunnerResult.ps1')
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'CoreCapabilityMatrix.ps1')
. (Join-Path $PSScriptRoot 'CoreTestFailureDiagnostics.ps1')

function Get-TestAdapterPath {
    param([string]$Target)
    if ($Target -cnotmatch '^[a-z][a-z0-9-]*$') { throw 'Invalid test target.' }
    $directory = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../test-adapters') -Directory |
        Where-Object Name -CEQ $Target
    if ($null -eq $directory) { throw "Unsupported test target: $Target." }
    $path = Join-Path $directory.FullName 'Adapter.ps1'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing adapter for test target: $Target." }
    return $path
}

Export-ModuleMember -Function *
