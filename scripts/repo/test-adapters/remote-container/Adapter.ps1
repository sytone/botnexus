Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1') -DisableNameChecking

function Assert-TestAdapterReceipt {
    param($Receipt, $Candidate, [string]$RunId, [string]$Mode, [string]$Root)
    if (($Receipt.version -isnot [int] -and $Receipt.version -isnot [long]) -or $Receipt.version -ne 2 -or
        $Receipt.runId -cne $RunId -or $Receipt.mode -cne $Mode) {
        throw 'Azure receipt schema or execution identity mismatch.'
    }
    foreach ($field in @('fingerprint', 'head', 'baseRef', 'baseCommit', 'tree')) {
        if ($Receipt.$field -cne $Candidate.$field) { throw "Azure receipt candidate $field mismatch." }
    }
    if ($Receipt.sourceSnapshot.version -ne 1 -or $Receipt.sourceSnapshot.verified -isnot [bool] -or
        -not $Receipt.sourceSnapshot.verified -or $Receipt.sourceSnapshot.digest -cne $Candidate.sourceSnapshot.digest -or
        $Receipt.sourceSnapshot.runId -cne $RunId) {
        throw 'Azure receipt source proof mismatch.'
    }
    Import-Module (Join-Path $PSScriptRoot 'RunnerReleaseCompatibility.psm1') -Force
    Assert-RunnerReleaseBinding -Binding $Receipt.runnerRelease -ManifestPath $env:BOTNEXUS_RUNNER_RELEASE_MANIFEST `
        -CandidateRoot $Root -DeployedImage $Receipt.runnerRelease.image -Mode $Mode `
        -ExecutionConfiguration $Receipt.executionConfiguration | Out-Null
}

function Get-TestAdapterExecutionId {
    param($Request, $Files, [string]$Root, $Tests)
    $execution = $Request.execution
    if ($Request.coreLane -cnotin @('linux', 'provider') -or $execution.operatingSystem -cne 'linux') { throw 'Linux/provider lane must prove Linux execution.' }
    foreach ($name in @($execution.receiptPath, $execution.providerResultPath)) {
        if (-not $Files.ContainsKey($name)) { throw 'Missing qualified Azure lane evidence.' }
    }
    $receipt = Get-Content -LiteralPath $Files[$execution.receiptPath] -Raw | ConvertFrom-Json
    $provider = Get-Content -LiteralPath $Files[$execution.providerResultPath] -Raw | ConvertFrom-Json
    Assert-TestAdapterReceipt -Receipt $receipt -Candidate $Request.candidate -RunId $execution.providerRunId -Mode core -Root $Root
    Assert-SourceSnapshotResult -Result $provider -Digest $Request.candidate.sourceSnapshot.digest -RunId $receipt.runId -Mode core
    return "azure:$($receipt.runId)"
}

function Invoke-TestAdapter {
    param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
    $BaseRef = $Options['BaseRef']
    if ($Request.scope -eq 'focused' -or $Request.buildOnly) {
        throw 'The qualified Azure image-entrypoint-v1 protocol does not support focused filters or build-only results. No mode substitution or host fallback.'
    }
    $providerPath = Join-Path $OutputPath 'azure'
    $log = Join-Path $OutputPath 'azure-adapter.log'
    $run = Invoke-BoundedProcess -FilePath pwsh -ArgumentList @(
        '-NoProfile', '-File', (Join-Path $PSScriptRoot 'Invoke-AzureBuildTest.ps1'),
        '-WorktreePath', $Root, '-BaseRef', $BaseRef, '-Mode', $Request.scope, '-OutputPath', $providerPath, '-KeepRemoteArtifacts'
    ) -LogPath $log -TimeoutSeconds $TimeoutSeconds
    $Result.evidence = @($log)
    $Result.completion.timedOut = $run.TimedOut
    $Result.status = if ($run.TimedOut) { 'timed-out' } else { 'failed' }
    $Result.exitCode = if ($run.TimedOut) { 124 } else { $run.ExitCode }
    if ($run.TimedOut) { throw 'Azure client wait timed out. Use the persisted existing recovery context; do not relaunch an uncertain provider execution.' }
    $providerResultPath = Join-Path $providerPath 'result.json'
    if (-not (Test-Path -LiteralPath $providerResultPath)) { throw 'Azure result evidence is missing. Existing qualification/approval prerequisites are unchanged.' }
    $provider = Get-Content -LiteralPath $providerResultPath -Raw | ConvertFrom-Json
    $Result.execution = [pscustomobject]@{
        technology = 'Azure Container Apps'; providerRunId = $provider.runId; recoveryRoot = $providerPath
        operatingSystem = 'linux'; receiptPath = 'azure-receipt.json'; providerResultPath = 'azure/result.json'
    }
    if ($run.ExitCode -ne 0) { throw 'Azure delegate failed. Inspect its retained result and recovery artifacts.' }
    Assert-SourceSnapshotResult -Result $provider -Digest $Request.candidate.sourceSnapshot.digest -RunId $provider.runId -Mode $Request.scope
    $gitDirectory = (Invoke-SnapshotGit $Root @('rev-parse', '--absolute-git-dir')).Trim()
    $receiptPath = Join-Path $gitDirectory 'botnexus-validation/azure-buildtest.json'
    $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
    Assert-TestAdapterReceipt -Receipt $receipt -Candidate $Request.candidate -RunId $provider.runId -Mode $Request.scope -Root $Root
    Copy-Item -LiteralPath $receiptPath -Destination (Join-Path $OutputPath 'azure-receipt.json')
    $trx = @(Get-ChildItem -LiteralPath $providerPath -Recurse -Filter '*.trx' -File | Select-Object -ExpandProperty FullName)
    $expected = if ($Request.scope -in @('unit', 'e2e', 'browser')) {
        @(Get-TestScopeProjectPaths -TestsRoot (Join-Path $Root 'tests') -Scope $Request.scope |
            ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
    }
    else {
        @(Get-ExpectedProjectsForMode -Mode $Request.scope -ExpectedProjects @(Get-ExpectedTestProjects (Join-Path $Root 'tests')) -E2EProject 'BotNexus.Integration.E2E.Tests')
    }
    $completed = @(Get-CompletedTestAssemblies $trx)
    $Result.completion.expectedProjects = $expected
    $Result.completion.completedProjects = @($expected | Where-Object { $_ -in $completed })
    $Result.completion.unfinishedProjects = @(Get-UnfinishedTestProjects -ExpectedProjects $expected -CompletedAssemblies $completed)
    $Result.completion.processExited = ($null -eq $provider.timeout -and $provider.exitCode -eq 0)
    $Result.rawTests = Get-TrxCaseSummary -Paths $trx
    $Result.completion.completedCases = $Result.rawTests.total
    $Result.tests = $provider.tests
    $Result.build = [pscustomobject]@{ status = $provider.timings.build.status.Replace('ok', 'passed'); exitCode = 0 }
    $Result.skipPolicy = [pscustomobject]@{ accepted = $provider.tests.isComplete; policy = 'RunnerResult-v1'; judgment = $provider.tests.failureReason }
    if ($Request.scope -eq 'full' -and $provider.tests.skipped -gt 0) { $Result.skipPolicy.accepted = $false; $Result.skipPolicy.judgment = 'Explicit full diagnostics require zero skips.' }
    $Result.evidence += @(Get-ChildItem -LiteralPath $providerPath -Recurse -File | Select-Object -ExpandProperty FullName)
    $Result.evidence += Join-Path $OutputPath 'azure-receipt.json'
    $Result.status = 'completed'; $Result.exitCode = 0
}
