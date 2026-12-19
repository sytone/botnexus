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

$fixture = [IO.Directory]::CreateTempSubdirectory('botnexus-impacted-').FullName
try {
    Push-Location -LiteralPath $fixture
    try {
        git init -q
        if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the impacted fixture.' }
        Copy-Item -LiteralPath (Join-Path $repoRoot 'dotnet-tools.json') -Destination $fixture
        $committed = 'integration/Example.ProviderTests/Example.ProviderTests.csproj'
        $working = 'unit/Example.Working.Tests/Example.Working.Tests.csproj'
        $architecture = 'architecture/Example.Architecture.Tests/Example.Architecture.Tests.csproj'
        $scenario = 'scenarios/Example.Scenarios.Tests/Example.Scenarios.Tests.csproj'
        foreach ($relative in @($committed, $working, $architecture, $scenario, 'unit/Example.Unchanged.Tests/Example.Unchanged.Tests.csproj')) {
            $path = Join-Path $fixture "tests/$relative"
            New-Item -ItemType Directory -Path (Split-Path -Parent $path) | Out-Null
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>' |
                Set-Content -LiteralPath $path
            'internal class Example {}' | Set-Content -LiteralPath (Join-Path (Split-Path -Parent $path) 'Example.cs')
        }
        function Save-FixtureCommit([string]$Message) {
            git -c core.autocrlf=false add --all
            if ($LASTEXITCODE -ne 0) { throw 'Could not stage the impacted fixture.' }
            git -c user.name=Fixture -c user.email=fixture@botnexus.invalid commit -qm $Message
            if ($LASTEXITCODE -ne 0) { throw 'Could not commit the impacted fixture.' }
        }
        Save-FixtureCommit 'baseline'
        '// branch change' | Add-Content -LiteralPath (Join-Path $fixture 'tests/integration/Example.ProviderTests/Example.cs')
        Save-FixtureCommit 'change provider tests'
        '// working change' | Add-Content -LiteralPath (Join-Path $fixture 'tests/unit/Example.Working.Tests/Example.cs')
    }
    finally { Pop-Location }

    $facade = Join-Path $fixture 'scripts/repo/test'
    $adapter = Join-Path $facade 'test-adapters/local'
    New-Item -ItemType Directory -Path $adapter | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-Tests.ps1') -Destination $facade
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'test-library') -Destination $facade -Recurse
    @'
param($Scope, $ProjectsFile, $Project)
if ($Scope -ne 'impacted') { throw "Expected impacted scope, received $Scope." }
[pscustomobject]@{ exitCode = 0; selection = @(Get-Content -LiteralPath $ProjectsFile) }
'@ | Set-Content -LiteralPath (Join-Path $adapter 'Adapter.ps1')
    $results = Join-Path $fixture 'dispatch results'
    $facadeOutput = & (Join-Path $facade 'Invoke-Tests.ps1') -Scope impacted -Environment local `
        -WorktreePath $fixture -From 'HEAD~1' -OutputPath $results
    if ($LASTEXITCODE -ne 0) { throw 'The impacted facade failed before dispatching its project list.' }
    $actual = @(($facadeOutput | ConvertFrom-Json).selection)
    $expected = @($committed, $working, $architecture, $scenario)
    if ($actual.Count -ne $expected.Count -or (Compare-Object $expected $actual)) {
        throw "Impacted selection must combine branch and working changes with both safety nets, excluding unchanged projects. Actual: $actual"
    }

    $projectsFile = Join-Path $fixture 'exact projects.txt'
    $selected = @(
        'unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj'
        'architecture/BotNexus.Architecture.Tests/BotNexus.Architecture.Tests.csproj'
    )
    Set-Content -LiteralPath $projectsFile -Value $selected
    $arguments = Get-BotNexusTestArguments -Scope impacted -ProjectsFile $projectsFile -ResultsDirectory results
    $properties = @($arguments | Where-Object { $_ -like '-p:*' })
    $graph = & dotnet msbuild (Join-Path $testsRoot 'dirs.proj') @properties -getItem:ProjectReference -nologo
    if ($LASTEXITCODE -ne 0) { throw 'Unable to evaluate the explicit impacted project graph.' }
    $actual = @((($graph -join "`n") | ConvertFrom-Json).Items.ProjectReference.FullPath)
    $expected = @($selected | ForEach-Object { [IO.Path]::GetFullPath($_, $testsRoot) })
    if ($actual.Count -ne $expected.Count -or (Compare-Object $expected $actual)) {
        throw 'The impacted project list did not reach MSBuild as exactly the two selected projects.'
    }

    $runtimeBin = Join-Path $fixture 'container bin'
    $results = Join-Path $fixture 'container results'
    New-Item -ItemType Directory -Path $runtimeBin, $results | Out-Null
    if ($IsWindows) {
        Set-Content -LiteralPath (Join-Path $runtimeBin 'podman.cmd') -Value "@echo off`r`necho podman fixture %*`r`nexit /b 37" -Encoding ascii
    }
    else {
        $shim = Join-Path $runtimeBin 'podman'
        Set-Content -LiteralPath $shim -Value "#!/bin/sh`necho podman fixture `"`$@`"`nexit 37" -Encoding utf8NoBOM
        & chmod +x $shim
        if ($LASTEXITCODE -ne 0) { throw 'Could not make the Podman fixture executable.' }
    }

    $previousPath = $env:PATH
    $previousExitCode = $global:LASTEXITCODE
    try {
        $env:PATH = $runtimeBin
        $result = & (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1') `
            -Scope core -Environment local-container -WorktreePath $fixture -OutputPath $results
    }
    finally {
        $env:PATH = $previousPath
        $global:LASTEXITCODE = $previousExitCode
    }

    if ($result.exitCode -ne 37 -or (Get-Content -LiteralPath $result.logPath -Raw) -notmatch 'podman fixture') {
        throw 'With only Podman on PATH, the adapter must preserve its exit code and log.'
    }

    # A linked worktree's .git file names a host path the container cannot resolve, so the
    # adapter must mount the shared git directory and point the container checkout at it.
    $linked = Join-Path $fixture 'linked worktree'
    $common = Join-Path $fixture 'common git'
    $gitDir = Join-Path $common 'worktrees/linked'
    $linkedResults = Join-Path $fixture 'linked results'
    New-Item -ItemType Directory -Path $linked, $gitDir, $linkedResults | Out-Null
    Set-Content -LiteralPath (Join-Path $linked '.git') -Value "gitdir: $gitDir" -Encoding utf8NoBOM
    Set-Content -LiteralPath (Join-Path $gitDir 'commondir') -Value '../..' -Encoding utf8NoBOM
    try {
        $env:PATH = $runtimeBin
        $result = & (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1') `
            -Scope core -Environment local-container -WorktreePath $linked -OutputPath $linkedResults
    }
    finally {
        $env:PATH = $previousPath
        $global:LASTEXITCODE = $previousExitCode
    }

    $log = Get-Content -LiteralPath $result.logPath -Raw
    $gitFile = Join-Path $linkedResults 'container.git'
    if ($log -notmatch [regex]::Escape("${common}:/git:ro") -or $log -notmatch [regex]::Escape("${gitFile}:/src/.git:ro") -or
        (Get-Content -LiteralPath $gitFile -Raw).Trim() -ne 'gitdir: /git/worktrees/linked') {
        throw "A linked worktree must mount its common git directory read-only and remap .git. Log: $log"
    }
}
finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}

Write-Host "Invoke-Tests contract: $($scopeFolders.Count + 6) passed / 0 failed."
