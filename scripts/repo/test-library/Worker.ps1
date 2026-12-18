<#
.SYNOPSIS
Executes application-owned build/test commands inside an adapter-owned container.
.DESCRIPTION
Internal worker for test.ps1; not a host execution entry point. Source restoration,
container inspection and network separation belong to the selected adapter.
.PARAMETER RequestPath
Captured request with exact candidate identity.
.PARAMETER Phase
Build with package-network access, or test with networking disabled.
.PARAMETER OutputPath
Container-owned evidence directory.
.PARAMETER TimeoutSeconds
Remaining bounded phase budget.
.PARAMETER RestoreConfigPath
Optional adapter-owned offline NuGet configuration; never host runtime configuration.
.EXAMPLE
pwsh -File scripts/repo/test-library/Worker.ps1 -RequestPath /input/request.json -Phase test
.OUTPUTS
Version 1 worker-result.json plus unchanged CORE completion and result artifacts.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RequestPath,
    [ValidateSet('build', 'test')][string]$Phase,
    [string]$OutputPath = '/evidence',
    [int]$TimeoutSeconds = 2100,
    [string]$RestoreConfigPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath '/input/container-owned')) { throw 'Internal container worker cannot execute on the host.' }
$root = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent | Split-Path -Parent
Set-Location $root
Import-Module (Join-Path $PSScriptRoot 'Testing.psm1') -DisableNameChecking
$request = Get-Content -LiteralPath $RequestPath -Raw | ConvertFrom-Json
$result = Get-EmptyUnifiedTestResult $request
$result.execution = [pscustomobject]@{ operatingSystem = $(if ($IsWindows) { 'windows' } elseif ($IsLinux) { 'linux' } else { 'unsupported' }) }
[IO.Directory]::CreateDirectory($OutputPath) | Out-Null
$clock = [Diagnostics.Stopwatch]::StartNew()
function Invoke-WorkerCommand {
    param([string]$Name, [string]$Executable, [string[]]$Arguments)
    $result.completion.processExited = $false
    $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds)
    if ($remaining -le 0) { $result.status = 'timed-out'; $result.exitCode = 124; throw 'Worker deadline expired.' }
    $log = Join-Path $OutputPath "$Name.log"
    $result.evidence += $log
    $run = Invoke-BoundedProcess -FilePath $Executable -ArgumentList $Arguments -LogPath $log -TimeoutSeconds $remaining -WorkingDirectory $root
    if ($run.TimedOut) {
        $result.status = 'timed-out'; $result.exitCode = 124; $result.completion.timedOut = $true
        throw "Worker phase timed out: $Name."
    }
    $result.completion.processExited = $true
    if ($run.ExitCode -ne 0) { $result.status = 'failed'; $result.exitCode = $run.ExitCode; throw "Worker phase failed: $Name (exit $($run.ExitCode))." }
}
try {
    if ($Phase -eq 'build') {
        $project = if ($request.project) { $request.project } else { 'dirs.proj' }
        if ($request.project.EndsWith('.ps1')) { throw 'Script fixtures use the source-reviewed local adapter; container script execution is not qualified.' }
        $restoreOptions = if ($RestoreConfigPath) { @('--configfile', $RestoreConfigPath) } else { @() }
        if ($request.scope -cne 'focused') {
            Invoke-WorkerCommand -Name tool-restore -Executable dotnet -Arguments (@('tool', 'restore') + $restoreOptions)
        }
        Invoke-WorkerCommand -Name restore -Executable dotnet -Arguments (@('restore', $project) + $restoreOptions)
        Invoke-WorkerCommand -Name build -Executable dotnet -Arguments @('build', $project, '--no-restore', '--nologo', '--tl:off')
        if (-not $request.buildOnly -and $request.scope -cne 'focused') {
            # Existing gateway/browser fixtures consume Release production binaries.
            $releaseOptions = if ($RestoreConfigPath) { @("-p:RestoreConfigFile=$RestoreConfigPath") } else { @() }
            Invoke-WorkerCommand -Name release-build -Executable dotnet -Arguments (@('build', 'src/dirs.proj', '-c', 'Release', '--nologo', '--tl:off') + $releaseOptions)
        }
        $result.build = [pscustomobject]@{ status = 'passed'; exitCode = 0 }
        $result.completion.processExited = $true
        $result.status = 'completed'; $result.exitCode = 0
    }
    else {
        $buildResult = Get-Content -LiteralPath (Join-Path $OutputPath 'worker-result.json') -Raw | ConvertFrom-Json
        if ($buildResult.runId -cne $request.runId -or $buildResult.candidate.fingerprint -cne $request.candidate.fingerprint -or
            $buildResult.build.status -ne 'passed') { throw 'Missing exact-run successful build evidence.' }
        $result.build = $buildResult.build
        $result.evidence = @($buildResult.evidence)
        $results = Join-Path $OutputPath 'test-results'
        [IO.Directory]::CreateDirectory($results) | Out-Null
        $completionPath = Join-Path $results 'completion.json'
        $projects = @(if ($request.scope -ne 'focused') {
            Get-TestScopeProjectPaths -TestsRoot (Join-Path $root 'tests') -Scope $request.scope
        })
        $expected = @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object -Unique)
        if ($request.scope -eq 'core') {
            $result.completion.expectedProjects = $expected
            $result.completion.unfinishedProjects = $expected
            $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds) - 30
            Invoke-WorkerCommand -Name core -Executable pwsh -Arguments @(
                '-NoProfile', '-File', (Join-Path $PSScriptRoot 'Invoke-BoundedCoreTests.ps1'),
                '-ResultsDirectory', $results, '-CompletionPath', $completionPath, '-TimeoutSeconds', "$remaining"
            )
            # Preserve the CI acceptance script and its exact floor, not a weaker substitute.
            Invoke-WorkerCommand -Name contract -Executable pwsh -Arguments @(
                '-NoProfile', '-File', (Join-Path $PSScriptRoot 'Assert-TestResultContract.ps1'),
                '-ResultsDirectory', $results, '-CompletionPath', $completionPath, '-MinimumTotal', '12000'
            )
        }
        elseif ($request.scope -in @('unit', 'e2e', 'browser')) {
            if ($projects.Count -eq 0) { throw "No projects found for scope: $($request.scope)." }
            $expected = @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
            if (@($expected | Sort-Object -Unique).Count -ne $expected.Count) {
                throw 'Selected test project names must be unique for result attribution.'
            }
            $result.completion.expectedProjects = $expected
            $result.completion.unfinishedProjects = $expected
            $index = 0
            foreach ($project in $projects) {
                Invoke-WorkerCommand -Name "scope-$index" -Executable dotnet -Arguments @(
                    'test', $project, '--no-build', '--nologo', '--tl:off', '--logger', "trx;LogFilePrefix=unified-$index",
                    '--results-directory', $results, '--blame-hang', '--blame-hang-dump-type', 'none', '--blame-hang-timeout', '10m'
                )
                $index++
            }
        }
        else {
            $project = if ($request.scope -eq 'focused') { $request.project } else { 'tests/dirs.proj' }
            $selection = @()
            if ($request.filter) { $selection = @('--filter', $request.filter) }
            if ($request.scope -eq 'focused') {
                $expected = @([IO.Path]::GetFileNameWithoutExtension($project))
                Invoke-WorkerCommand -Name discovery -Executable dotnet -Arguments (@('test', $project, '--no-build', '--list-tests', '--nologo', '--tl:off') + $selection)
                $lines = @(Get-Content -LiteralPath (Join-Path $OutputPath 'discovery.log'))
                $header = [Array]::IndexOf($lines, 'The following Tests are available:')
                if ($header -lt 0) { throw 'Focused test discovery is unavailable; expected cases cannot be established.' }
                $names = @($lines[($header + 1)..($lines.Count - 1)] | Where-Object { $_ -match '^    \S' })
                if ($names.Count -eq 0) { throw 'Focused filter discovered no cases.' }
                $result.completion.expectedCases = $names.Count
            }
            $result.completion.expectedProjects = $expected
            $result.completion.unfinishedProjects = $expected
            Invoke-WorkerCommand -Name tests -Executable dotnet -Arguments (@(
                'test', $project, '--no-build', '--nologo', '--tl:off', '--logger', 'trx;LogFilePrefix=unified',
                '--results-directory', $results, '--blame-hang', '--blame-hang-dump-type', 'none', '--blame-hang-timeout', '10m'
            ) + $selection)
        }
        $trx = @(Get-ChildItem -LiteralPath $results -Recurse -Filter '*.trx' -File | Select-Object -ExpandProperty FullName)
        $minimum = if ($request.scope -in @('core', 'e2e', 'full')) { 12000 } else { 0 }
        $result.tests = Get-RunnerTestResult -TrxPaths $trx -RequireZeroSkipped -MinimumTotal $minimum
        $completed = @(Get-CompletedTestAssemblies -TrxPaths $trx)
        $result.completion.expectedProjects = $expected
        $result.completion.completedProjects = @($expected | Where-Object { $_ -in $completed })
        $result.completion.unfinishedProjects = @(Get-UnfinishedTestProjects -ExpectedProjects $expected -CompletedAssemblies $completed)
        $result.rawTests = Get-TrxCaseSummary -Paths $trx
        $result.completion.completedCases = $result.rawTests.total
        $result.completion.processExited = $true
        $result.skipPolicy = [pscustomobject]@{ accepted = $result.tests.isComplete; policy = 'RunnerResult-v1'; judgment = $result.tests.failureReason }
        $result.evidence += $trx
        if (Test-Path -LiteralPath $completionPath) { $result.evidence += $completionPath }
        $result.completion | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputPath 'completion.json')
        $result.status = 'completed'; $result.exitCode = 0
        Assert-UnifiedTestResult -Request $request -Result $result
    }
}
catch [System.Management.Automation.PipelineStoppedException] {
    $result.status = 'cancelled'; $result.exitCode = 130; $result.completion.cancelled = $true
    $result.failureReason = 'Worker execution cancelled.'
}
catch {
    $result.failureReason = $_.Exception.Message
    if ($result.status -eq 'completed') { $result.status = 'failed' }
    if ($result.exitCode -eq 0) { $result.exitCode = 1 }
    if ($Phase -eq 'build') { $result.build = [pscustomobject]@{ status = 'failed'; exitCode = $result.exitCode } }
    Write-Warning $result.failureReason
}
finally {
    if ($Phase -eq 'test') {
        $partialRoot = Join-Path $OutputPath 'test-results'
        if (Test-Path -LiteralPath $partialRoot) {
            $partialTrx = @(Get-ChildItem -LiteralPath $partialRoot -Recurse -File -Filter '*.trx' | Select-Object -ExpandProperty FullName)
            $result.evidence += $partialTrx
            try {
                $result.rawTests = Get-TrxCaseSummary -Paths $partialTrx
                $result.completion.completedCases = $result.rawTests.total
                $result.tests = Get-RunnerTestResult -TrxPaths $partialTrx -RequireZeroSkipped -MinimumTotal $(if ($request.scope -in @('core', 'e2e', 'full')) { 12000 } else { 0 })
                $completed = @(Get-CompletedTestAssemblies -TrxPaths $partialTrx)
                $result.completion.completedProjects = @($result.completion.expectedProjects | Where-Object { $_ -in $completed })
                $result.completion.unfinishedProjects = @(Get-UnfinishedTestProjects -ExpectedProjects $result.completion.expectedProjects -CompletedAssemblies $completed)
            }
            catch { $result.status = 'failed'; $result.exitCode = 1; $result.failureReason = "Partial test evidence is malformed: $($_.Exception.Message)" }
        }
    }
    $result | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $OutputPath 'worker-result.json') -Encoding utf8NoBOM
}
exit $result.exitCode
