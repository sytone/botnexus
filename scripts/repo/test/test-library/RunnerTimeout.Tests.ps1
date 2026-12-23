# Tests for the runner's self-imposed deadline and per-project attribution (#3305).
#
# A run killed from outside leaves no result and cannot name the project still executing.
# These tests pin the logic that replaces that outcome: attribution derived from whatever TRX
# exist when the deadline expires, and a bounded child process that is killed on time.
#
# Every function under test is pure, apart from MSBuild evaluation of tests/dirs.proj and
# Invoke-BoundedProcess, which is exercised against a real short-lived pwsh child.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot 'RunnerTimeout.ps1')

$script:failures = @()
function Assert-True {
    param([bool]$Condition, [string]$Because)
    if (-not $Condition) { $script:failures += $Because }
}
function Assert-Equal {
    param($Expected, $Actual, [string]$Because)
    if ($Expected -ne $Actual) { $script:failures += "$Because Expected '$Expected', got '$Actual'." }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) "rt3305-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $root -Force | Out-Null

function New-Trx {
    param([string]$Path, [string[]]$Assemblies)
    $rows = ($Assemblies | ForEach-Object {
        "    <UnitTest name=`"t`" storage=`"/work/src/tests/$_/bin/Debug/net10.0/$_.dll`" />"
    }) -join "`n"
    @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <TestDefinitions>
$rows
  </TestDefinitions>
</TestRun>
"@ | Set-Content -Path $Path
}

# --- Get-CompletedTestAssemblies -----------------------------------------------------------

$results = Join-Path $root 'test-results'
New-Item -ItemType Directory -Path $results -Force | Out-Null
New-Trx -Path (Join-Path $results 'a.trx') -Assemblies @('BotNexus.Gateway.Tests')
New-Trx -Path (Join-Path $results 'b.trx') -Assemblies @('BotNexus.Architecture.Tests', 'BotNexus.Gateway.Tests')

# 5. Assemblies come from the ROWS, not the filenames. dotnet test writes every project's TRX
#    into one directory with the same prefix, so filenames carry no project identity at all.
$completed = @(Get-CompletedTestAssemblies -TrxPaths @((Join-Path $results 'a.trx'), (Join-Path $results 'b.trx')))
Assert-Equal 2 $completed.Count "5: expected 2 distinct assemblies, got $($completed -join ',')"
Assert-True ($completed -contains 'BotNexus.Gateway.Tests') '5: gateway assembly not detected'
Assert-True ($completed -contains 'BotNexus.Architecture.Tests') '5: architecture assembly not detected'

# 6. THE CENTRAL PROPERTY: a TRX TRUNCATED BY A KILL still attributes. This is the whole point
#    -- a run destroyed mid-write leaves malformed XML, and an [xml] cast would throw and
#    surrender the only evidence the run produced. Text scanning survives it.
$truncated = Join-Path $results 'partial.trx'
Set-Content -Path $truncated -Value '<TestRun><TestDefinitions><UnitTest storage="/work/tests/BotNexus.Cron.Tests/bin/BotNexus.Cron.Tests.dll" /><UnitTe'
$partial = @(Get-CompletedTestAssemblies -TrxPaths @($truncated))
Assert-True ($partial -contains 'BotNexus.Cron.Tests') '6: a truncated TRX yielded no attribution -- the kill path is unreadable'
$xmlThrew = $false
try { [xml](Get-Content -LiteralPath $truncated -Raw) } catch { $xmlThrew = $true }
Assert-True $xmlThrew '6: fixture is not actually malformed, so the truncation property is vacuous'

# 7. A missing or empty path is skipped, not fatal. Finalisation runs on the failure path and
#    must never throw there -- throwing would lose the artifacts it exists to save.
Assert-Equal 0 @(Get-CompletedTestAssemblies -TrxPaths @((Join-Path $results 'nope.trx'))).Count '7: missing TRX was not tolerated.'
Assert-Equal 0 @(Get-CompletedTestAssemblies -TrxPaths @()).Count '7: empty input was not tolerated.'

# 7b. FALSE-ACCUSATION REGRESSION, measured not imagined. A real green run
#     (20260818002247-be34bc61) emitted this exact shape: the project directory is
#     BotNexus.Agent.Core.Tests but <AssemblyName> renames the dll to BotNexus.AgentCore.Tests,
#     and the whole path is LOWERCASED. Matching on the dll basename alone reported a project
#     that had just passed 438 tests as never having run. The project DIRECTORY must therefore
#     be recorded too.
$renamed = Join-Path $results 'renamed.trx'
Set-Content -Path $renamed -Value '<TestRun><TestDefinitions><UnitTest storage="/work/src/tests/unit/agent/botnexus.agent.core.tests/bin/debug/net10.0/botnexus.agentcore.tests.dll" /></TestDefinitions></TestRun>'
$renamedSet = @(Get-CompletedTestAssemblies -TrxPaths @($renamed))
Assert-True ($renamedSet -contains 'BotNexus.Agent.Core.Tests') `
    "7b: an AssemblyName-renamed project was not attributed to its directory: $($renamedSet -join ',')"
Assert-True ($renamedSet -contains 'BotNexus.AgentCore.Tests') '7b: the dll name itself was dropped'

# --- Get-TraversalProjectPaths / Get-ExpectedTestProjects -----------------------------------

$tests = Join-Path $root 'tests'
foreach ($p in @('gateway/BotNexus.Gateway.Tests', 'e2e/BotNexus.Integration.E2E.Tests', 'harness/BotNexus.Scenarios.Harness', 'conformance/BotNexus.Providers.Conformance.Tests')) {
    New-Item -ItemType Directory -Path (Join-Path $tests $p) -Force | Out-Null
}
$testSdk = '<Project><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>'
Set-Content -Path (Join-Path $tests 'gateway/BotNexus.Gateway.Tests/BotNexus.Gateway.Tests.csproj') -Value $testSdk
Set-Content -Path (Join-Path $tests 'e2e/BotNexus.Integration.E2E.Tests/BotNexus.Integration.E2E.Tests.csproj') -Value $testSdk
# Real shapes measured in tests/: a shared harness with no test SDK, and a support library
# that explicitly opts out. dotnet test never runs either, so neither may be accused.
Set-Content -Path (Join-Path $tests 'harness/BotNexus.Scenarios.Harness/BotNexus.Scenarios.Harness.csproj') -Value '<Project><ItemGroup><PackageReference Include="xunit" /></ItemGroup></Project>'
Set-Content -Path (Join-Path $tests 'conformance/BotNexus.Providers.Conformance.Tests/BotNexus.Providers.Conformance.Tests.csproj') -Value '<Project><PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>'

$paths = @(Get-ChildItem -LiteralPath $tests -Recurse -Filter '*.csproj' | Select-Object -ExpandProperty FullName)
$expected = @(Get-ExpectedTestProjects -ProjectPaths ($paths + (Join-Path $root 'absent/Missing.csproj')))
# 8. Only runnable test projects are expected. A non-test project produces no TRX by design, so
#    counting it would name it as unfinished on EVERY timeout; a missing path is ignored.
Assert-Equal 2 $expected.Count "8: expected 2 runnable projects, got $($expected -join ',')"
Assert-True ($expected -notcontains 'BotNexus.Scenarios.Harness') '8b: a project with no test SDK was treated as expected'
Assert-True ($expected -notcontains 'BotNexus.Providers.Conformance.Tests') '8b: IsTestProject=false was ignored'

# 9. The real core scope is evaluated from tests/dirs.proj, so attribution matches what dotnet
#    test was told to run: scenarios are in, the quarantined browser/E2E suites are out.
$repoTraversal = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '../../../..')) 'tests/dirs.proj'
$coreNames = @(Get-TraversalProjectPaths -TraversalPath $repoTraversal -Scope 'core' | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
Assert-True ($coreNames -contains 'BotNexus.Scenarios.Tests') '9: core scope does not include the scenarios.'
Assert-True ($coreNames -contains 'BotNexus.Architecture.Tests') '9: core scope does not include architecture.'
Assert-True (-not ($coreNames | Where-Object { $_ -like '*E2E.Tests' -and $_ -notlike '*.Integration.Tests' })) "9: core scope selected an E2E project: $($coreNames -join ',')"

# --- Get-UnfinishedTestProjects ------------------------------------------------------------

# 10. The projects that produced no results are named.
$unfinished = @(Get-UnfinishedTestProjects -ExpectedProjects $expected -CompletedAssemblies @('BotNexus.Gateway.Tests'))
Assert-Equal 1 $unfinished.Count "10: expected 1 unfinished project, got $($unfinished -join ',')"
Assert-Equal 'BotNexus.Integration.E2E.Tests' $unfinished[0] '10: wrong project attributed.'

# 11. A fully reported run has nothing outstanding -- the negative case, without which 10
#     could pass by always returning a non-empty set.
Assert-Equal 0 @(Get-UnfinishedTestProjects -ExpectedProjects $expected -CompletedAssemblies @('BotNexus.Gateway.Tests', 'BotNexus.Integration.E2E.Tests')).Count '11: complete run reported outstanding projects.'

# 12. Matching is case-insensitive: assembly casing on a case-sensitive Linux filesystem must
#     not manufacture a phantom unfinished project.
Assert-Equal 0 @(Get-UnfinishedTestProjects -ExpectedProjects @('BotNexus.Gateway.Tests') -CompletedAssemblies @('botnexus.gateway.tests')).Count '12: casing produced a phantom unfinished project.'

# --- Invoke-BoundedProcess -----------------------------------------------------------------

$pwshPath = (Get-Process -Id $PID).Path

# 19. A process that finishes inside its deadline is NOT reported as timed out, and its exit
#     code is passed through. Without this the bound would fail every run closed.
$log = Join-Path $root 'fast.log'
$fast = Invoke-BoundedProcess -FilePath $pwshPath -ArgumentList @('-NoProfile', '-Command', 'Write-Host hello-3305; exit 0') -LogPath $log -TimeoutSeconds 60 -PollMilliseconds 100
Assert-Equal $false $fast.TimedOut '19: a fast process was reported as timed out.'
Assert-Equal 0 $fast.ExitCode '19: exit code not passed through.'
Assert-True ((Get-Content -LiteralPath $log -Raw) -match 'hello-3305') '19: child output was not captured to the log'

# 20. A NON-ZERO exit is passed through as-is and is not confused with a timeout. A genuine
#     test failure and a hang must remain distinguishable -- conflating them is the defect.
$failLog = Join-Path $root 'fail.log'
$failed = Invoke-BoundedProcess -FilePath $pwshPath -ArgumentList @('-NoProfile', '-Command', 'exit 7') -LogPath $failLog -TimeoutSeconds 60 -PollMilliseconds 100
Assert-Equal 7 $failed.ExitCode '20: non-zero exit code not passed through.'
Assert-Equal $false $failed.TimedOut '20: a failing process was misreported as timed out.'

# 21. THE MECHANISM: a process that overruns is KILLED and reported as timed out, and control
#     RETURNS to the caller -- which is what makes the finalise-and-upload path reachable at
#     all. The platform kill it replaces never returns control to anything.
$hangLog = Join-Path $root 'hang.log'
$hang = Invoke-BoundedProcess -FilePath $pwshPath -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 120') -LogPath $hangLog -TimeoutSeconds 3 -PollMilliseconds 100
Assert-Equal $true $hang.TimedOut '21: an overrunning process was not reported as timed out.'
Assert-True ($hang.ElapsedSeconds -lt 60) "21: the bound did not actually cut the run short ($($hang.ElapsedSeconds)s)"
Assert-True ($hang.ElapsedSeconds -ge 3) "21: returned before the deadline could have expired ($($hang.ElapsedSeconds)s)"

# 22. The real child process must receive a collector value containing spaces as ONE token.
#     PowerShell's -File binder splits --collect:<value> itself, so use a probe token without
#     the option prefix to isolate the process-launch boundary (the actual runner uses dotnet).
#     Start-Process's string-array API flattens unquoted tokens on Windows.
$probePath = Join-Path $root 'argv-probe.ps1'
Set-Content -LiteralPath $probePath -Value '$args | ConvertTo-Json -Compress' -Encoding utf8
$argvLog = Join-Path $root 'argv.log'
$filter = 'FullyQualifiedName!~BotNexus.Integration.E2E&FullyQualifiedName!~BotNexus.E2E'
$argvRun = Invoke-BoundedProcess -FilePath $pwshPath `
    -ArgumentList @('-NoProfile', '-File', $probePath, 'collector:XPlat Code Coverage', '--filter', $filter) `
    -LogPath $argvLog -TimeoutSeconds 60 -PollMilliseconds 100
Assert-Equal 0 $argvRun.ExitCode '22: argv probe did not exit successfully.'
try {
    $observedArguments = @(Get-Content -LiteralPath $argvLog -Raw | ConvertFrom-Json)
    Assert-Equal 3 $observedArguments.Count '22: collector or filter was split into multiple arguments.'
    if ($observedArguments.Count -ge 3) {
        Assert-Equal 'collector:XPlat Code Coverage' $observedArguments[0] '22: collector name did not survive as one argument.'
        Assert-Equal '--filter' $observedArguments[1] '22: filter switch was lost.'
        Assert-Equal $filter $observedArguments[2] '22: filter value changed at the child boundary.'
    }
} catch {
    $script:failures += "22: argv probe did not emit parseable JSON: $($_.Exception.Message)"
}

Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue

if ($script:failures.Count) {
    Write-Host "FAILED ($($script:failures.Count)):" -ForegroundColor Red
    $script:failures | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
    exit 1
}
Write-Host 'RunnerTimeout.Tests.ps1: PASS' -ForegroundColor Green
exit 0
