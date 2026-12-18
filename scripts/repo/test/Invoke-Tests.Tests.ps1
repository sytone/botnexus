#requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1')

$scopeFolders = [ordered]@{
    unit = @('unit')
    integration = @('integration')
    architecture = @('architecture')
    e2e = @('e2e')
    browser = @('browser')
    core = @('unit', 'integration', 'architecture')
}
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$testsRoot = Join-Path $repoRoot 'tests'
foreach ($scope in $scopeFolders.Keys) {
    $arguments = Get-BotNexusTestArguments -Scope $scope -ResultsDirectory 'results with spaces'
    if ($arguments[0] -ne 'test' -or $arguments[1] -ne 'tests/dirs.proj' -or
        $arguments -notcontains "-p:BotNexusTestScope=$scope" -or $arguments -notcontains 'results with spaces') {
        throw "Scope '$scope' did not reach the test traversal with intact arguments."
    }

    $graph = & dotnet msbuild (Join-Path $testsRoot 'dirs.proj') "-p:BotNexusTestScope=$scope" -getItem:ProjectReference -nologo
    if ($LASTEXITCODE -ne 0) { throw "Unable to evaluate the '$scope' test graph." }

    $actual = @((($graph -join "`n") | ConvertFrom-Json).Items.ProjectReference.FullPath)
    $expected = @(foreach ($folder in $scopeFolders[$scope]) {
        Get-ChildItem -LiteralPath (Join-Path $testsRoot $folder) -Recurse -File -Filter '*.csproj' |
            Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]' |
            Select-Object -ExpandProperty FullName
    })
    if ($expected.Count -eq 0 -or (Compare-Object ($expected | Sort-Object) ($actual | Sort-Object))) {
        throw "Scope '$scope' does not select exactly its test folders."
    }
}

$project = 'tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj'
$arguments = Get-BotNexusTestArguments -Scope focused -Project $project -Filter 'Name~Example' -ResultsDirectory results
if ($arguments[1] -ne $project -or $arguments -notcontains 'Name~Example' -or $arguments -like '-p:BotNexusTestScope=*') {
    throw 'Focused execution did not preserve its project and filter.'
}

$rejected = $false
try {
    Get-BotNexusTestArguments -Scope core -Project $project -ResultsDirectory results | Out-Null
}
catch {
    if ($_.Exception.Message -notlike '*only*focused*') { throw }
    $rejected = $true
}
if (-not $rejected) { throw 'A project override must not turn CORE into a focused run.' }

Write-Host "Invoke-Tests contract: $($scopeFolders.Count + 2) passed / 0 failed."
