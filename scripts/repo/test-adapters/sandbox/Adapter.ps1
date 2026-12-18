Import-Module (Join-Path $PSScriptRoot '../../test-library/Testing.psm1') -DisableNameChecking

function Get-TestAdapterExecutionId {
    param($Request, $Files, [string]$Root, $Tests)
    $execution = $Request.execution
    if ($Request.coreLane -cne 'windows' -or $execution.qualified -ne $true) { throw 'Windows lane requires qualified offline Windows Sandbox evidence.' }
    if (-not $Files.ContainsKey($execution.proofPath)) { throw 'Missing Sandbox source proof.' }
    Assert-WindowsSandboxReady -Request $Request -Proof (Get-Content -LiteralPath $Files[$execution.proofPath] -Raw | ConvertFrom-Json)
    return "sandbox:$($Request.runId)"
}

function Assert-SandboxArtifactPath {
    param([string]$Root, [string]$Path, [ValidateSet('testing', 'test-toolchains')][string]$Area)
    $rootPath = [IO.Path]::GetFullPath($Root).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $prefix = [IO.Path]::GetFullPath((Join-Path $rootPath "artifacts/$Area")) + [IO.Path]::DirectorySeparatorChar
    $current = [IO.Path]::GetFullPath($Path)
    if (-not $current.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Windows Sandbox paths must be run-owned children of worktree artifacts/$Area."
    }
    while ($current.Length -ge $rootPath.Length) {
        if (Test-Path -LiteralPath $current) {
            if ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Windows Sandbox path traverses a reparse point: $current."
            }
        }
        if ($current.Equals($rootPath, [StringComparison]::OrdinalIgnoreCase)) { break }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

function Get-WindowsSandboxConfiguration {
    param([string]$Root, [string]$RunRoot, [int]$TimeoutSeconds)
    Assert-SandboxArtifactPath -Root $Root -Path $RunRoot -Area testing
    $runPath = [IO.Path]::GetFullPath($RunRoot)
    $inputFolder = [Security.SecurityElement]::Escape((Join-Path $runPath 'payload'))
    $evidenceFolder = [Security.SecurityElement]::Escape((Join-Path $runPath 'sandbox-evidence'))
    @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <VGpu>Disable</VGpu>
  <ProtectedClient>Enable</ProtectedClient>
  <MemoryInMB>4096</MemoryInMB>
  <MappedFolders>
    <MappedFolder><HostFolder>$inputFolder</HostFolder><SandboxFolder>C:\input</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$evidenceFolder</HostFolder><SandboxFolder>C:\evidence</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand><Command>C:\input\toolchain\pwsh\pwsh.exe -NoProfile -File C:\input\SandboxBootstrap.ps1 -TimeoutSeconds $TimeoutSeconds</Command></LogonCommand>
</Configuration>
"@
}

function Assert-WindowsSandboxReady {
    param($Request, $Proof)
    if ($Proof.version -ne 1 -or $Proof.runId -cne $Request.runId -or $Proof.head -cne $Request.candidate.head -or
        $Proof.digest -cne $Request.candidate.sourceSnapshot.digest -or $Proof.verified -isnot [bool] -or $Proof.verified -ne $true -or
        $Proof.guestUser -cne 'WDAGUtilityAccount') { throw 'Windows Sandbox source/readiness identity is not qualified.' }
    if ($Proof.networkAdaptersUp -ne 0) { throw 'Windows Sandbox has an active network adapter; live gateway access is forbidden.' }
}

function Invoke-TestAdapter {
    param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
    $ToolchainPath = $Options['SandboxToolchainPath']
    $Result.execution = [pscustomobject]@{
        technology = 'Windows Sandbox'; qualified = $false; processId = $null; providerRunId = $null
        operatingSystem = 'windows'; proofPath = 'sandbox-evidence/sandbox-ready.json'
    }
    if (-not $ToolchainPath) { throw 'Windows Sandbox requires an explicitly prepared offline toolchain. No container equivalence or host fallback.' }
    $Result.execution.providerRunId = $Request.runId
    if (-not [OperatingSystem]::IsWindows()) { throw 'Windows Sandbox is available only on a qualified Windows host.' }
    $executable = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsSandbox.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'Windows Sandbox is not installed; it will not be enabled automatically.' }
    # A pre-existing client could attach this launch to somebody else's VM.
    if (@(Get-Process | Where-Object ProcessName -in @('WindowsSandbox', 'WindowsSandboxClient')).Count -gt 0) {
        throw 'An existing Windows Sandbox client is active. Do not reuse or stop another session.'
    }
    $configuration = Get-WindowsSandboxConfiguration -Root $Root -RunRoot $OutputPath -TimeoutSeconds $TimeoutSeconds
    $toolchainRoot = [IO.Path]::GetFullPath($ToolchainPath)
    Assert-SandboxArtifactPath -Root $Root -Path $toolchainRoot -Area test-toolchains
    foreach ($relative in @('pwsh/pwsh.exe', 'dotnet/dotnet.exe', 'git/cmd/git.exe', 'node/node.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $toolchainRoot $relative) -PathType Leaf)) { throw "Missing offline Sandbox tool: $relative." }
    }
    if (@(Get-ChildItem -LiteralPath (Join-Path $toolchainRoot 'feed') -File -Filter '*.nupkg').Count -eq 0) {
        throw 'Sandbox offline NuGet feed is empty.'
    }
    foreach ($item in @(Get-Item -LiteralPath $toolchainRoot) + @(Get-ChildItem -LiteralPath $toolchainRoot -Force -Recurse)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Sandbox toolchain contains an unsupported link: $($item.FullName)." }
    }
    $allowed = @('pwsh', 'dotnet', 'git', 'node', 'feed', 'browsers')
    foreach ($item in Get-ChildItem -LiteralPath $toolchainRoot -Force) {
        if (-not $item.PSIsContainer -or $item.Name -notin $allowed) { throw 'Sandbox toolchain must contain tools/package archives only, not host configuration or runtime state.' }
    }
    $lease = [Threading.Mutex]::new($false, 'Global\BotNexus.UnifiedTesting.WindowsSandbox')
    $leased = $false
    $process = $null
    $payload = Join-Path $OutputPath 'payload'
    $capture = Join-Path $payload 'capture'
    $evidence = Join-Path $OutputPath 'sandbox-evidence'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try {
        $leased = $lease.WaitOne(0)
        if (-not $leased) { throw 'Another unified Windows Sandbox run owns the host-wide lease.' }
        [IO.Directory]::CreateDirectory($capture) | Out-Null
        [IO.Directory]::CreateDirectory($evidence) | Out-Null
        $manifest = Get-SourceSnapshotManifest -RepoRoot $Root -CaptureRoot $capture
        if ($manifest.digest -cne $Request.candidate.sourceSnapshot.digest) { throw 'Source changed before Sandbox capture.' }
        $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $payload 'source-manifest.json') -Encoding utf8NoBOM
        $Request | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $payload 'request.json') -Encoding utf8NoBOM
        [IO.Compression.ZipFile]::CreateFromDirectory($capture, (Join-Path $payload 'workspace.zip'))
        Remove-Item -LiteralPath $capture -Recurse -Force
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../../test-library/SourceSnapshot.psm1') -Destination $payload
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Bootstrap.ps1') -Destination (Join-Path $payload 'SandboxBootstrap.ps1')
        Set-Content -LiteralPath (Join-Path $payload 'container-owned') -Value $Request.runId
        $bundleLog = Join-Path $OutputPath 'bundle.log'
        $bundle = Invoke-BoundedProcess -FilePath git -ArgumentList @('-C', $Root, 'bundle', 'create', (Join-Path $payload 'repository.bundle'), 'HEAD', 'origin/main') `
            -LogPath $bundleLog -TimeoutSeconds ([Math]::Max(1, $TimeoutSeconds - [int]$clock.Elapsed.TotalSeconds))
        $Result.evidence += $bundleLog
        if ($bundle.TimedOut -or $bundle.ExitCode -ne 0) { throw 'Sandbox source bundle creation did not complete.' }
        $copiedTools = Join-Path $payload 'toolchain'
        [IO.Directory]::CreateDirectory($copiedTools) | Out-Null
        foreach ($item in Get-ChildItem -LiteralPath $toolchainRoot -Directory) { Copy-Item -LiteralPath $item.FullName -Destination $copiedTools -Recurse }
        $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds)
        if ($remaining -le 30) { $Result.status = 'timed-out'; $Result.exitCode = 124; throw 'Sandbox staging exceeded its deadline.' }
        $configuration = Get-WindowsSandboxConfiguration -Root $Root -RunRoot $OutputPath -TimeoutSeconds $remaining
        $configPath = Join-Path $OutputPath 'run.wsb'
        Set-Content -LiteralPath $configPath -Value $configuration -Encoding utf8NoBOM
        if (@(Get-Process | Where-Object ProcessName -in @('WindowsSandbox', 'WindowsSandboxClient')).Count -gt 0) {
            throw 'A Windows Sandbox client appeared during staging; this launch is not qualified.'
        }
        $start = [Diagnostics.ProcessStartInfo]::new($executable)
        $start.UseShellExecute = $false
        $start.ArgumentList.Add($configPath)
        $process = [Diagnostics.Process]::Start($start)
        if ($null -eq $process) { throw 'Windows Sandbox did not start.' }
        $Result.status = 'failed'
        $Result.execution.processId = $process.Id
        $donePath = Join-Path $evidence 'sandbox-done.json'
        while (-not (Test-Path -LiteralPath $donePath)) {
            if ($clock.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
                $Result.status = 'timed-out'; $Result.exitCode = 124; $Result.completion.timedOut = $true
                throw 'Windows Sandbox exceeded its execution deadline.'
            }
            if ($process.HasExited -and $process.ExitCode -ne 0) { throw "Windows Sandbox launcher failed (exit $($process.ExitCode))." }
            Start-Sleep -Milliseconds 500
        }
        $done = Get-Content -LiteralPath $donePath -Raw | ConvertFrom-Json
        if ($done.runId -cne $Request.runId -or $done.status -ne 'completed') { throw "Sandbox bootstrap failed: $($done.failureReason)." }
        $proof = Get-Content -LiteralPath (Join-Path $evidence 'sandbox-ready.json') -Raw | ConvertFrom-Json
        Assert-WindowsSandboxReady -Request $Request -Proof $proof
        $worker = Get-Content -LiteralPath (Join-Path $evidence 'worker-result.json') -Raw | ConvertFrom-Json
        Assert-UnifiedTestResult -Request $Request -Result $worker
        foreach ($field in @('status', 'exitCode', 'failureReason', 'build', 'tests', 'rawTests', 'completion', 'skipPolicy')) { $Result.$field = $worker.$field }
        $Result.execution.qualified = $true
    }
    finally {
        try {
            if ($null -ne $process) {
                try {
                    if (-not $process.HasExited -and -not $process.WaitForExit(15000)) {
                        $process.Kill($true)
                        if (-not $process.WaitForExit(15000)) { throw 'Owned Windows Sandbox client did not terminate.' }
                    }
                }
                finally { $process.Dispose() }
            }
        }
        finally {
            try {
                if (Test-Path -LiteralPath $capture) { Remove-Item -LiteralPath $capture -Recurse -Force }
                if (Test-Path -LiteralPath $evidence) {
                    $Result.evidence += @(Get-ChildItem -LiteralPath $evidence -Recurse -File | Select-Object -ExpandProperty FullName)
                    $partialPath = Join-Path $evidence 'worker-result.json'
                    if (Test-Path -LiteralPath $partialPath) {
                        $partial = Get-Content -LiteralPath $partialPath -Raw | ConvertFrom-Json
                        if ($partial.runId -cne $Request.runId -or $partial.candidate.fingerprint -cne $Request.candidate.fingerprint) {
                            throw 'Partial Sandbox result identity does not match.'
                        }
                        $timedOut = $Result.completion.timedOut -or $partial.completion.timedOut
                        $cancelled = $Result.completion.cancelled -or $partial.completion.cancelled
                        foreach ($field in @('build', 'tests', 'rawTests', 'completion', 'skipPolicy')) { $Result.$field = $partial.$field }
                        $Result.completion.timedOut = $timedOut
                        $Result.completion.cancelled = $cancelled
                        if ($partial.status -eq 'timed-out') { $Result.status = 'timed-out'; $Result.exitCode = 124 }
                    }
                }
            }
            finally {
                if ($leased) { $lease.ReleaseMutex() }
                $lease.Dispose()
            }
        }
    }
}
