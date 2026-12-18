Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1') -DisableNameChecking

function Assert-LocalContainerMountProof {
    throw 'Local-container actual mount provenance is unverified; execution and capability evidence are blocked.'
}

function Get-TestAdapterExecutionId {
    param($Request, $Files, [string]$Root, $Tests)
    Assert-LocalContainerMountProof
    $execution = $Request.execution
    if ($Request.coreLane -cne 'linux' -or $execution.operatingSystem -cne 'linux') { throw 'Local-container capability evidence requires the Linux lane.' }
    foreach ($name in @($execution.inspectionPath, $execution.proofPath, 'worker-result.json')) {
        if (-not $Files.ContainsKey($name)) { throw 'Missing mount-free local-container lane proof.' }
    }
    $inspection = Get-Content -LiteralPath $Files[$execution.inspectionPath] -Raw | ConvertFrom-Json
    Assert-TestContainer -Inspection $inspection
    if ($inspection.Id -cne $execution.container -or $inspection.Image -cne $execution.image) { throw 'Container lane identity mismatch.' }
    $worker = Get-Content -LiteralPath $Files['worker-result.json'] -Raw | ConvertFrom-Json
    if ($worker.runId -cne $Request.runId -or $worker.execution.operatingSystem -cne 'linux') { throw 'Missing Linux worker proof.' }
    $proof = Get-Content -LiteralPath $Files[$execution.proofPath] -Raw | ConvertFrom-Json
    Assert-SourceSnapshotResult -Result ([pscustomobject]@{
        sourceSnapshot = $proof; runId = $Request.runId; mode = 'core'; exitCode = 0; tests = $Tests
    }) -Digest $Request.candidate.sourceSnapshot.digest -RunId $Request.runId -Mode core
    return "$($execution.technology):$($inspection.Id)"
}

function Invoke-TestAdapter {
    param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
    $Engine = $Options['ContainerEngine']
    $Connection = $Options['ContainerConnection']
    $Image = $Options['ContainerImage']
    if (-not $Connection -or -not $Image) { throw 'An explicit dedicated container connection/context and toolchain image are required. No implicit engine or host fallback.' }
    Assert-LocalContainerMountProof
    $prefix = if ($Engine -eq 'podman') { @('--connection', $Connection) } else { @('--context', $Connection) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $engineState = @{ sequence = 0 }
    function Invoke-TestEngine {
        param([string[]]$Arguments, [int]$Budget = 0)
        $engineState.sequence++
        $log = Join-Path $OutputPath "engine-$($engineState.sequence).log"
        $remaining = if ($Budget -gt 0) { $Budget } else { $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds) }
        if ($remaining -le 0) { $Result.status = 'timed-out'; $Result.exitCode = 124; throw 'Container adapter deadline expired.' }
        $run = Invoke-BoundedProcess -FilePath $Engine -ArgumentList ($prefix + $Arguments) -LogPath $log -TimeoutSeconds $remaining
        $Result.evidence += $log
        if ($run.TimedOut) { $Result.status = 'timed-out'; $Result.exitCode = 124; $Result.completion.timedOut = $true; throw 'Container engine command timed out.' }
        if ($run.ExitCode -ne 0) { throw "Container engine command failed (exit $($run.ExitCode)); inspect $log." }
        return (Get-Content -LiteralPath $log -Raw).Trim()
    }
    $name = "bn-testing-$($Request.runId)"
    $buildName = "$name-build"
    $builtImage = "localhost/bn-testing:$($Request.runId)"
    $buildCreated = $false; $testCreated = $false; $imageCreated = $false
    $payload = Join-Path $OutputPath 'payload'
    $capture = Join-Path $payload 'capture'
    [IO.Directory]::CreateDirectory($capture) | Out-Null
    $manifest = Get-SourceSnapshotManifest -RepoRoot $Root -CaptureRoot $capture
    if ($manifest.digest -cne $Request.candidate.sourceSnapshot.digest) { throw 'Source changed before container capture.' }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $payload 'source-manifest.json') -Encoding utf8NoBOM
    $Request | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $payload 'request.json') -Encoding utf8NoBOM
    [IO.Compression.ZipFile]::CreateFromDirectory($capture, (Join-Path $payload 'workspace.zip'))
    Remove-Item -LiteralPath $capture -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../test-library/SourceSnapshot.psm1') -Destination $payload
    Invoke-SnapshotGit $Root @('bundle', 'create', (Join-Path $payload 'repository.bundle'), 'HEAD', 'origin/main') | Out-Null
    Set-Content -LiteralPath (Join-Path $payload 'container-owned') -Value $Request.runId
    try {
        Invoke-TestEngine @('create', '--name', $buildName, '--network', 'bridge', '--entrypoint', 'sleep', '--workdir', '/source', $Image, 'infinity') | Out-Null
        $buildCreated = $true
        $inspection = @(Invoke-TestEngine @('inspect', $buildName) | ConvertFrom-Json)[0]
        if (@($inspection.Mounts).Count -ne 0) { throw 'Even build containers must not mount host state.' }
        Invoke-TestEngine @('cp', (Join-Path $payload '.'), "${buildName}:/input") | Out-Null
        Invoke-TestEngine @('start', $buildName) | Out-Null
        $restore = "git clone /input/repository.bundle /source; if (`$LASTEXITCODE -ne 0) { throw 'Clone failed' }; git -C /source checkout --detach '$($Request.candidate.head)'; if (`$LASTEXITCODE -ne 0) { throw 'Candidate checkout failed' }; Import-Module /input/SourceSnapshot.psm1; `$m = Get-Content /input/source-manifest.json -Raw | ConvertFrom-Json; `$proof = Restore-SourceSnapshot -Root /source -Archive /input/workspace.zip -Manifest `$m -RunId '$($Request.runId)'; [IO.Directory]::CreateDirectory('/evidence') | Out-Null; `$proof | ConvertTo-Json | Set-Content /evidence/source-proof.json"
        Invoke-TestEngine @('exec', $buildName, 'pwsh', '-NoProfile', '-Command', $restore) | Out-Null
        $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds) - 60
        Invoke-TestEngine @('exec', $buildName, 'pwsh', '-NoProfile', '-File', '/source/scripts/repo/test-library/Worker.ps1',
            '-RequestPath', '/input/request.json', '-Phase', 'build', '-TimeoutSeconds', "$remaining") | Out-Null
        Invoke-TestEngine @('cp', "${buildName}:/evidence/.", $OutputPath) | Out-Null
        if (-not $Request.buildOnly) {
            Invoke-TestEngine @('stop', '--time', '5', $buildName) | Out-Null
            Invoke-TestEngine @('commit', $buildName, $builtImage) | Out-Null
            $imageCreated = $true
            Invoke-TestEngine @('create', '--name', $name, '--network', 'none', '--entrypoint', 'sleep', '--workdir', '/source', $builtImage, 'infinity') | Out-Null
            $testCreated = $true
            $inspection = @(Invoke-TestEngine @('inspect', $name) | ConvertFrom-Json)[0]
            Assert-TestContainer -Inspection $inspection
            $inspection | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath (Join-Path $OutputPath 'container-inspection.json') -Encoding utf8NoBOM
            $Result.execution = [pscustomobject]@{
                technology = $Engine; connection = $Connection; container = $inspection.Id; image = $inspection.Image; mounts = @(); network = 'none'
                operatingSystem = $null; inspectionPath = 'container-inspection.json'; proofPath = 'source-proof.json'
            }
            Invoke-TestEngine @('start', $name) | Out-Null
            $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds) - 60
            Invoke-TestEngine @('exec', $name, 'pwsh', '-NoProfile', '-File', '/source/scripts/repo/test-library/Worker.ps1',
                '-RequestPath', '/input/request.json', '-Phase', 'test', '-TimeoutSeconds', "$remaining") | Out-Null
            Invoke-TestEngine @('cp', "${name}:/evidence/.", $OutputPath) | Out-Null
        }
        $worker = Get-Content -LiteralPath (Join-Path $OutputPath 'worker-result.json') -Raw | ConvertFrom-Json
        Assert-UnifiedTestResult -Request $Request -Result $worker
        if (-not $Request.buildOnly) { $Result.execution.operatingSystem = $worker.execution.operatingSystem }
        foreach ($field in @('status', 'exitCode', 'failureReason', 'build', 'tests', 'rawTests', 'completion', 'skipPolicy')) { $Result.$field = $worker.$field }
        $Result.evidence += @(Get-ChildItem -LiteralPath $OutputPath -File -Recurse | Where-Object { $_.FullName -notlike "$payload*" } | Select-Object -ExpandProperty FullName)
    }
    finally {
        # Retain partial results even when exec failed; cleanup only this run's named resources.
        $cleanupFailures = [Collections.Generic.List[string]]::new()
        foreach ($entry in @(@{ created = $testCreated; name = $name }, @{ created = $buildCreated; name = $buildName })) {
            if ($entry.created -and $Result.status -ne 'completed') {
                $partialPath = Join-Path $OutputPath "$($entry.name)-partial"
                [IO.Directory]::CreateDirectory($partialPath) | Out-Null
                try {
                    Invoke-TestEngine @('cp', "$($entry.name):/evidence/.", $partialPath) -Budget 30 | Out-Null
                    $Result.evidence += @(Get-ChildItem -LiteralPath $partialPath -Recurse -File | Select-Object -ExpandProperty FullName)
                    $partialResult = Join-Path $partialPath 'worker-result.json'
                    if (Test-Path -LiteralPath $partialResult) {
                        $worker = Get-Content -LiteralPath $partialResult -Raw | ConvertFrom-Json
                        if ($worker.runId -cne $Request.runId -or $worker.candidate.fingerprint -cne $Request.candidate.fingerprint) {
                            throw 'Partial worker identity does not match this run.'
                        }
                        if ($entry.name -eq $name -or -not $testCreated) {
                            foreach ($field in @('build', 'tests', 'rawTests', 'completion', 'skipPolicy')) { $Result.$field = $worker.$field }
                            if ($worker.status -ne 'completed') { $Result.status = $worker.status; $Result.exitCode = $worker.exitCode; $Result.failureReason = $worker.failureReason }
                        }
                    }
                }
                catch { Write-Warning "Partial container evidence unavailable: $($_.Exception.Message)" }
            }
            if ($entry.created) {
                try { Invoke-TestEngine @('rm', '--force', $entry.name) -Budget 30 | Out-Null }
                catch { $cleanupFailures.Add("Owned container cleanup failed for $($entry.name): $($_.Exception.Message)") }
            }
        }
        if ($imageCreated) {
            try { Invoke-TestEngine @('rmi', $builtImage) -Budget 30 | Out-Null }
            catch { $cleanupFailures.Add("Owned image cleanup failed: $($_.Exception.Message)") }
        }
        Remove-Item -LiteralPath (Join-Path $payload 'workspace.zip'), (Join-Path $payload 'repository.bundle') -Force
        if ($cleanupFailures.Count -gt 0) {
            $Result.status = 'failed'; $Result.exitCode = 1
            throw ($cleanupFailures -join [Environment]::NewLine)
        }
    }
}
