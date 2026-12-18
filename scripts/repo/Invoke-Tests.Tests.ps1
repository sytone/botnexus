[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent
$entryPoint = Join-Path $PSScriptRoot 'Invoke-Tests.ps1'
$libraryRoot = Join-Path $PSScriptRoot 'test-library'
$adapterRoot = Join-Path $repoRoot 'tests/test-adapters'
$failures = [Collections.Generic.List[string]]::new()

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        $failures.Add($Message)
    }
}

function Assert-Equal([object]$Expected, [object]$Actual, [string]$Message) {
    if ($Expected -ne $Actual) {
        $failures.Add("$Message Expected '$Expected', got '$Actual'.")
    }
}

$environments = @('local', 'local-container', 'remote-container', 'sandbox')
$scopes = @('focused', 'core', 'full')

Assert-True (Test-Path -LiteralPath $entryPoint -PathType Leaf) 'Invoke-Tests.ps1 must exist.'
Assert-True (Test-Path -LiteralPath $libraryRoot -PathType Container) 'test-library must exist.'
Assert-True (Test-Path -LiteralPath (Join-Path $libraryRoot 'Testing.psm1') -PathType Leaf) 'The shared Testing module must exist.'

foreach ($environmentName in $environments) {
    $adapter = Join-Path $adapterRoot $environmentName 'Adapter.ps1'
    Assert-True (Test-Path -LiteralPath $adapter -PathType Leaf) "The $environmentName adapter must exist."
}

if (Test-Path -LiteralPath $entryPoint -PathType Leaf) {
    $entryText = Get-Content -LiteralPath $entryPoint -Raw
    Assert-True ($entryText -match '\[ValidateSet\(.+focused.+core.+full') 'Invoke-Tests.ps1 must validate test scopes.'
    Assert-True ($entryText -match '\[ValidateSet\(.+local.+local-container.+remote-container.+sandbox') 'Invoke-Tests.ps1 must validate test environments.'
    Assert-True ($entryText -match 'Invoke-TestAdapter') 'Invoke-Tests.ps1 must dispatch through a shared adapter contract.'
    Assert-True ($entryText -match 'TrxPaths') 'Invoke-Tests.ps1 must return TRX evidence.'
    Assert-True ($entryText -match 'validationComplete') 'Invoke-Tests.ps1 must return a completion flag.'

    $tokens = $null
    $parseErrors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile(
        $entryPoint,
        [ref]$tokens,
        [ref]$parseErrors)
    Assert-Equal 0 $parseErrors.Count 'Invoke-Tests.ps1 parser errors.'
}

foreach ($environmentName in $environments) {
    $adapter = Join-Path $adapterRoot $environmentName 'Adapter.ps1'
    if (Test-Path -LiteralPath $adapter -PathType Leaf) {
        $adapterText = Get-Content -LiteralPath $adapter -Raw
        Assert-True ($adapterText -match 'Invoke-TestAdapter') "$environmentName adapter must implement Invoke-TestAdapter."
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Error $_ -ErrorAction Continue }
    exit 1
}

Write-Host 'Invoke-Tests facade tests passed.' -ForegroundColor Green
exit 0
