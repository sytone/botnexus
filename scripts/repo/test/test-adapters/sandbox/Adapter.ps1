<#
.SYNOPSIS
Runs BotNexus tests in a disposable Windows Sandbox.
.DESCRIPTION
Windows Sandbox is a clean Windows guest that is discarded when it closes, so it suits
repeatable install and Windows UI testing without maintaining a VM. The worktree snapshot is
built inside the guest with the host's .NET SDK, which is mapped read-only together with Git,
the git metadata and the host NuGet cache (used as a read-only fallback folder). Only the run
directory is writable; the guest writes TRX, test.log and an exit-code marker there and then
shuts down. Requires the Windows Sandbox optional feature (Containers-DisposableClientVM), and
only one Sandbox can run at a time. Invoke this adapter through Invoke-Tests.ps1.
.EXAMPLE
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Environment sandbox -Project tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj
Run the domain suite in a fresh Windows guest and collect result.json and TRX under artifacts/testing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scope,
    [Parameter(Mandatory)][string]$Environment,
    [string]$Project,
    [string]$ProjectsFile,
    [string]$Filter,
    [Parameter(Mandatory)][string]$WorktreePath,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $IsWindows) { throw 'Windows Sandbox is only available on Windows.' }
$sandboxExe = Join-Path ([Environment]::GetFolderPath('System')) 'WindowsSandbox.exe'
if (-not (Test-Path -LiteralPath $sandboxExe -PathType Leaf)) {
    throw 'Windows Sandbox is not enabled. Enable the Containers-DisposableClientVM optional feature and restart.'
}
# The VM process alone identifies a running Sandbox: the client and server processes linger for
# a while after the guest shuts down.
$vmProcess = 'vmmemWindowsSandbox'
if (Get-Process -Name $vmProcess -ErrorAction SilentlyContinue) {
    throw 'A Windows Sandbox is already running, and only one can run at a time. Close it and retry.'
}
if ($Project) {
    $projectPath = [IO.Path]::GetFullPath($Project, $WorktreePath)
    $Project = [IO.Path]::GetRelativePath($WorktreePath, $projectPath)
    if ($Project -like '..*' -or [IO.Path]::IsPathRooted($Project) -or [IO.Path]::GetExtension($Project) -ne '.csproj') {
        throw 'Sandbox focused runs require a .csproj inside the worktree.'
    }
}

$dotnetRoot = Split-Path -Parent (Get-Command -Name dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$gitRoot = Split-Path -Parent (Split-Path -Parent (Get-Command -Name git -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source)
$nugetCache = ((& dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$snapshot = New-BotNexusSourceSnapshot -WorktreePath $WorktreePath -OutputPath $OutputPath
$guestGitDir = if ($snapshot.RelativeGitDir -eq '.') { 'C:/git' } else { "C:/git/$($snapshot.RelativeGitDir)" }

$guestProjectsFile = if ($ProjectsFile) { "C:\results\$([IO.Path]::GetFileName($ProjectsFile))" }
$selection = @{ Scope = $Scope; Project = $Project; Filter = $Filter; ProjectsFile = $guestProjectsFile
    ResultsDirectory = 'C:\results\trx'; Configuration = $Configuration }
$commands = @(if (-not $NoBuild) { , (Get-BotNexusTestArguments @selection -Build) }) + @(, (Get-BotNexusTestArguments @selection -NoBuild))
$quoted = foreach ($command in $commands) { "& dotnet $(($command | ForEach-Object { "'" + ($_ -replace "'", "''") + "'" }) -join ' ')" }

# The guest has only Windows PowerShell. Each command stops the run at the first failure, and the
# marker is written last so the host never collects a partial result. The NuGet fallback folder is
# passed as an MSBuild environment property, leaving the shared argument builder unchanged.
$guestScript = @"
`$env:PATH = 'C:\tools\dotnet;C:\tools\git\cmd;' + `$env:PATH
`$env:DOTNET_ROOT = 'C:\tools\dotnet'
`$env:DOTNET_NOLOGO = '1'
`$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
`$env:RestoreAdditionalProjectFallbackFolders = 'C:\nuget-host'
`$code = 1
try {
    New-Item -ItemType Directory -Path C:\src -Force | Out-Null
    & tar.exe -xf C:\results\source.tar -C C:\src
    if (`$LASTEXITCODE -ne 0) { throw 'Unable to extract the source snapshot.' }
    [IO.File]::WriteAllText('C:\src\.git', "gitdir: $guestGitDir``n")
    & git config --global --add safe.directory '*'
    Set-Location C:\src
    `$code = 0
$(($quoted | ForEach-Object { "    if (`$code -eq 0) { $_; `$code = `$LASTEXITCODE }" }) -join "`n")
}
catch { Write-Output `$_; `$code = 1 }
[IO.File]::WriteAllText('C:\results\exitcode.txt', [string]`$code)
Stop-Computer -Force
"@
Set-Content -LiteralPath (Join-Path $OutputPath 'run.ps1') -Value $guestScript -Encoding utf8BOM

$mappings = @(
    @($OutputPath, 'C:\results', 'false'),
    @($snapshot.GitCommonDir, 'C:\git', 'true'),
    @($dotnetRoot, 'C:\tools\dotnet', 'true'),
    @($gitRoot, 'C:\tools\git', 'true'),
    @($nugetCache, 'C:\nuget-host', 'true')
) | ForEach-Object {
    $hostFolder = [Security.SecurityElement]::Escape([IO.Path]::TrimEndingDirectorySeparator($_[0]))
    "    <MappedFolder><HostFolder>$hostFolder</HostFolder><SandboxFolder>$($_[1])</SandboxFolder><ReadOnly>$($_[2])</ReadOnly></MappedFolder>"
}
$wsbPath = Join-Path $OutputPath 'run.wsb'
Set-Content -LiteralPath $wsbPath -Encoding utf8NoBOM -Value @"
<Configuration>
  <MemoryInMB>8192</MemoryInMB>
  <MappedFolders>
$($mappings -join "`n")
  </MappedFolders>
  <LogonCommand><Command>cmd.exe /c powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\results\run.ps1 &gt; C:\results\test.log 2&gt;&amp;1</Command></LogonCommand>
</Configuration>
"@

$marker = Join-Path $OutputPath 'exitcode.txt'
$logPath = Join-Path $OutputPath 'test.log'
# A first boot can take several minutes; a large scope then builds and tests inside the guest.
$deadline = [DateTime]::UtcNow.AddMinutes(90)
$script:printed = 0L
# The guest still holds test.log open, so stream new output with shared read access.
function Write-NewLogOutput {
    if (-not (Test-Path -LiteralPath $logPath)) { return }
    $stream = [IO.File]::Open($logPath, 'Open', 'Read', 'ReadWrite')
    try {
        [void]$stream.Seek($script:printed, 'Begin')
        $chunk = [IO.StreamReader]::new($stream).ReadToEnd()
        $script:printed = $stream.Length
        if ($chunk) { Write-Host -NoNewline $chunk }
    }
    finally { $stream.Dispose() }
}

$vmSeen = $false
try {
    Start-Process -FilePath $sandboxExe -ArgumentList "`"$wsbPath`""
    while (-not (Test-Path -LiteralPath $marker)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Windows Sandbox did not finish within 90 minutes.' }
        Start-Sleep -Seconds 5
        if (Get-Process -Name $vmProcess -ErrorAction SilentlyContinue) { $vmSeen = $true }
        elseif ($vmSeen -and -not (Test-Path -LiteralPath $marker)) { throw 'Windows Sandbox closed before the run finished.' }
        Write-NewLogOutput
    }
    Write-NewLogOutput
    $exitCode = [int](Get-Content -LiteralPath $marker -Raw).Trim()
}
finally {
    # Closing the server ends the guest; the guest shuts itself down once the marker is written,
    # so this only applies after a timeout or interruption.
    if (-not (Test-Path -LiteralPath $marker)) {
        Get-Process -Name 'WindowsSandboxServer' -ErrorAction SilentlyContinue | ForEach-Object { Stop-Process -Id $_.Id -Force }
    }
    # Wait for the VM to go so a following run is not refused as concurrent.
    $vmDeadline = [DateTime]::UtcNow.AddMinutes(2)
    while ((Get-Process -Name $vmProcess -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $vmDeadline) { Start-Sleep -Seconds 2 }
    Remove-Item -LiteralPath $snapshot.Archive -Force -ErrorAction SilentlyContinue
}
exit $exitCode
