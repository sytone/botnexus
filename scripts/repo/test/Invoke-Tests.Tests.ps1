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
    core = @('unit', 'integration', 'architecture', 'scenarios')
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

$defaults = @(
    @('pester', $null, 'local'),
    @('ci-core', $null, 'local'),
    @('focused', $project, 'local'),
    @('focused', 'tests\unit\domain\BotNexus.Domain.Tests\BotNexus.Domain.Tests.csproj', 'local'),
    @('focused', 'tests/integration/BotNexus.Gateway.Integration.Tests/BotNexus.Gateway.Integration.Tests.csproj', 'local-container'),
    @('focused', $null, 'local-container'),
    @('unit', $null, 'local-container'),
    @('impacted', $null, 'local-container'),
    @('browser', $null, 'local-container'),
    @('core', $null, 'local-container'))
foreach ($case in $defaults) {
    $actualEnvironment = Get-BotNexusDefaultTestEnvironment -Scope $case[0] -Project $case[1]
    if ($actualEnvironment -ne $case[2]) {
        throw "Scope '$($case[0])' with project '$($case[1])' defaulted to '$actualEnvironment' instead of '$($case[2])'."
    }
}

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
    # A runner that exits 0 without proving its results must not pass; one with a TRX must.
    'exit 0' | Set-Content -LiteralPath (Join-Path $adapter 'Adapter.ps1')
    $results = Join-Path $fixture 'unproven results'
    $verdict = & (Join-Path $facade 'Invoke-Tests.ps1') -Scope impacted -Environment local `
        -WorktreePath $fixture -From 'HEAD~1' -OutputPath $results 3> $null
    if ($LASTEXITCODE -ne 1 -or ($verdict | ConvertFrom-Json).failureReason -ne 'missing-test-results') {
        throw 'A zero exit without test results must fail the run.'
    }
    @'
param($Scope, $OutputPath)
if ($Scope -ne 'impacted') { throw "Expected impacted scope, received $Scope." }
Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1')
New-BotNexusMinimalTrx -TrxPath (Join-Path $OutputPath 'fixture.trx') -TestName fixture -ExitCode 0 | Out-Null
exit 0
'@ | Set-Content -LiteralPath (Join-Path $adapter 'Adapter.ps1')
    $results = Join-Path $fixture 'dispatch results'
    & (Join-Path $facade 'Invoke-Tests.ps1') -Scope impacted -Environment local `
        -WorktreePath $fixture -From 'HEAD~1' -OutputPath $results | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The impacted facade failed before dispatching its project list.' }
    $actual = @(Get-Content -LiteralPath (Join-Path $results 'projects.txt'))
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
    $listing = Join-Path $fixture 'snapshot listing.txt'
    New-Item -ItemType Directory -Path $runtimeBin, $results | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $fixture 'tests/unit/Example.Working.Tests/bin') | Out-Null
    'build output' | Set-Content -LiteralPath (Join-Path $fixture 'tests/unit/Example.Working.Tests/bin/out.dll')
    'bin/' | Set-Content -LiteralPath (Join-Path $fixture '.gitignore')
    $realGit = (Get-Command -Name git -CommandType Application | Select-Object -First 1).Source
    # PATH holds only these shims, so no real Docker can shadow the Podman fixture. The fake
    # engine accepts every non-run command and records the snapshot it was handed while the
    # adapter still holds it.
    if ($IsWindows) {
        Set-Content -LiteralPath (Join-Path $runtimeBin 'git.cmd') -Value "@`"$realGit`" %*" -Encoding ascii
        Set-Content -LiteralPath (Join-Path $runtimeBin 'tar.cmd') -Value "@`"$env:SystemRoot\System32\tar.exe`" %*" -Encoding ascii
        Set-Content -LiteralPath (Join-Path $runtimeBin 'podman.cmd') -Encoding ascii -Value (
            "@echo off`r`nif not `"%1`"==`"run`" exit /b 0`r`necho podman fixture %*`r`nset `"out=%~4`"`r`ncall set `"out=%%out::/results=%%`"`r`ncall `"$env:SystemRoot\System32\tar.exe`" -tf `"%%out%%\source.tar`" > `"$listing`"`r`nexit /b 37")
    }
    else {
        $realTar = (Get-Command -Name tar -CommandType Application | Select-Object -First 1).Source
        foreach ($shim in @(
            @('git', "#!/bin/sh`nexec '$realGit' `"`$@`""),
            @('tar', "#!/bin/sh`nexec '$realTar' `"`$@`""),
            @('podman', "#!/bin/sh`n[ `"`$1`" = run ] || exit 0`necho podman fixture `"`$@`"`n'$realTar' -tf `"`${4%:/results}/source.tar`" > '$listing'`nexit 37"))) {
            $path = Join-Path $runtimeBin $shim[0]
            Set-Content -LiteralPath $path -Value $shim[1] -Encoding utf8NoBOM
            & chmod +x $path
            if ($LASTEXITCODE -ne 0) { throw 'Could not make the container fixture executable.' }
        }
    }

    function Invoke-ContainerFixture(
        [string]$Worktree, [string]$Output, [string]$Scope = 'core',
        [string]$Project, [string]$ProjectsFile) {
        $previousPath = $env:PATH
        $previousExitCode = $global:LASTEXITCODE
        try {
            $env:PATH = $runtimeBin
            & (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1') `
                -Scope $Scope -Project $Project -ProjectsFile $ProjectsFile `
                -Environment local-container -WorktreePath $Worktree -OutputPath $Output
            [pscustomobject]@{ ExitCode = $LASTEXITCODE; Log = Get-Content -LiteralPath (Join-Path $Output 'test.log') -Raw }
        }
        finally {
            $env:PATH = $previousPath
            $global:LASTEXITCODE = $previousExitCode
        }
    }

    $result = Invoke-ContainerFixture $fixture $results
    $log = $result.Log
    if ($result.ExitCode -ne 37 -or $log -notmatch 'podman fixture') {
        throw 'With only Podman on PATH, the adapter must preserve its exit code and log.'
    }
    $snapshotFiles = @(Get-Content -LiteralPath $listing)
    if ($snapshotFiles -notcontains 'tests/unit/Example.Working.Tests/Example.cs' -or
        @($snapshotFiles | Where-Object { $_ -like '*/bin/*' }).Count -ne 0 -or
        (Test-Path -LiteralPath (Join-Path $results 'source.tar'))) {
        throw "The container must receive a transient snapshot of working files without ignored build output. Snapshot: $snapshotFiles"
    }
    $commonGit = Join-Path $fixture '.git'
    if ($log -notmatch [regex]::Escape("${commonGit}:/git:ro") -or $log -notmatch 'BOTNEXUS_GITDIR=/git(\s|$)') {
        throw "A main checkout must mount its git directory read-only. Log: $log"
    }

    $expectedImage = 'botnexus-test:{0}' -f (Get-FileHash -LiteralPath (
        Join-Path $PSScriptRoot 'test-adapters/local-container/Containerfile') -Algorithm SHA256).Hash.Substring(0, 12).ToLowerInvariant()
    foreach ($case in @(
        @{ Name = 'focused managed'; Scope = 'focused'; Project = "tests/$working"; Projects = @() },
        @{ Name = 'focused javascript'; Scope = 'focused'; Project = 'tests/unit/extensions/BotNexus.Extensions.Channels.SignalR.BlazorClient.Tests/BotNexus.Extensions.Channels.SignalR.BlazorClient.Tests.csproj'; Projects = @() },
        @{ Name = 'impacted managed'; Scope = 'impacted'; Project = $null; Projects = $selected },
        @{ Name = 'impacted javascript'; Scope = 'impacted'; Project = $null; Projects = @('unit/extensions/BotNexus.Extensions.Channels.SignalR.BlazorClient.Mobile.Tests/BotNexus.Extensions.Channels.SignalR.BlazorClient.Mobile.Tests.csproj') }
    )) {
        $caseResults = Join-Path $fixture $case.Name
        New-Item -ItemType Directory -Path $caseResults | Out-Null
        $caseProjectsFile = $null
        if ($case.Projects.Count -gt 0) {
            $caseProjectsFile = Join-Path $caseResults 'projects.txt'
            Set-Content -LiteralPath $caseProjectsFile -Value $case.Projects
        }
        $result = Invoke-ContainerFixture -Worktree $fixture -Output $caseResults -Scope $case.Scope `
            -Project $case.Project -ProjectsFile $caseProjectsFile
        $caseLog = $result.Log
        if ($result.ExitCode -ne 37 -or -not $caseLog.Contains($expectedImage) -or
            $caseLog.Contains('apt-get install') -or $caseLog.Contains('node --version')) {
            throw "The cached toolchain image must replace per-run Node provisioning for '$($case.Name)'. Log: $caseLog"
        }
    }

    # A linked worktree's .git file names a host path the container cannot resolve, so the
    # container must be pointed at the worktree's directory inside the shared git mount.
    $linked = Join-Path ([IO.Path]::GetDirectoryName($fixture)) "$([IO.Path]::GetFileName($fixture))-linked"
    git -C $fixture worktree add -q --detach $linked
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the linked worktree fixture.' }
    try {
        $linkedResults = Join-Path $fixture 'linked results'
        New-Item -ItemType Directory -Path $linkedResults | Out-Null
        $log = (Invoke-ContainerFixture $linked $linkedResults).Log
        $name = [IO.Path]::GetFileName($linked)
        if ($log -notmatch [regex]::Escape("${commonGit}:/git:ro") -or $log -notmatch [regex]::Escape("BOTNEXUS_GITDIR=/git/worktrees/$name")) {
            throw "A linked worktree must mount the common git directory and target its own git directory. Log: $log"
        }
    }
    finally {
        git -C $fixture worktree remove --force $linked
    }
}
finally {
    Remove-Item -LiteralPath $fixture -Recurse -Force
}

# Script tests mix Pester suites with plain scripts that signal failure through their exit code,
# which Invoke-Pester alone would report as passing. Each file must be judged on its own.
$scriptFixture = [IO.Directory]::CreateTempSubdirectory('botnexus-pester-').FullName
try {
    git -C $scriptFixture init -q
    if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the pester fixture.' }
    $scriptTests = @{
        'scripts/Pass.Tests.ps1' = "Describe 'fixture' { It 'passes' { 1 | Should -Be 1 } }"
        'scripts/repo/nested/Plain.Tests.ps1' = 'exit 0'
        'scripts/repo/Ignored.ps1' = 'exit 1'
    }
    foreach ($relative in $scriptTests.Keys) {
        $path = Join-Path $scriptFixture $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        Set-Content -LiteralPath $path -Value $scriptTests[$relative]
    }
    function Invoke-PesterScope([string]$Output) {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Invoke-Tests.ps1') -Scope pester -Environment local `
            -WorktreePath $scriptFixture -OutputPath $Output *> $null
        $exitCode = $LASTEXITCODE
        $result = Get-Content -LiteralPath (Join-Path $Output 'result.json') -Raw | ConvertFrom-Json
        [pscustomobject]@{ ExitCode = $exitCode; Passed = $result.passed; Failed = $result.failed }
    }

    $green = Invoke-PesterScope (Join-Path $scriptFixture 'out green')
    if ($green.ExitCode -ne 0 -or $green.Passed -ne 2 -or $green.Failed -ne 0) {
        throw "The pester scope must run every scripts/**/*.Tests.ps1 file and only those. Actual: $green"
    }

    Set-Content -LiteralPath (Join-Path $scriptFixture 'scripts/Fail.Tests.ps1') -Value "Describe 'fixture' { It 'fails' { 1 | Should -Be 2 } }"
    Set-Content -LiteralPath (Join-Path $scriptFixture 'scripts/repo/nested/Plain.Tests.ps1') -Value 'exit 3'
    $red = Invoke-PesterScope (Join-Path $scriptFixture 'out red')
    if ($red.ExitCode -eq 0 -or $red.Passed -ne 1 -or $red.Failed -ne 2) {
        throw "The pester scope must fail both a failing Pester suite and a plain script's nonzero exit. Actual: $red"
    }
}
finally {
    Remove-Item -LiteralPath $scriptFixture -Recurse -Force
}

Write-Output "Invoke-Tests contract: $($scopeFolders.Count + 14) passed / 0 failed."
