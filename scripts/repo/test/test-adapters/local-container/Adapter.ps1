<#
.SYNOPSIS
Runs BotNexus tests in an ephemeral local container.
.DESCRIPTION
Uses Docker when it is on PATH, otherwise Podman. The worktree's tracked and untracked,
non-ignored files are copied into the container as a snapshot, so the container never
writes bin/obj into the host checkout and file-heavy tests avoid the slow host bind mount.
The git directory is mounted read-only for tests that inspect the repository. Node.js is
installed inside the ephemeral SDK container only when the selected projects include the
SignalR JavaScript fixtures. Managed-only selections do not contact a package mirror.
Invoke this adapter through Invoke-Tests.ps1.
.EXAMPLE
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Environment local-container -Project tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj
Run the domain suite in the local container engine and collect result.json and TRX under artifacts/testing.
.EXAMPLE
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Environment local-container -Project tests/unit/extensions/BotNexus.Extensions.Channels.SignalR.BlazorClient.Tests/BotNexus.Extensions.Channels.SignalR.BlazorClient.Tests.csproj
Run the SignalR client suite, provisioning Node.js inside the container if the SDK image lacks it.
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

if ($Project) {
    $projectPath = [IO.Path]::GetFullPath($Project, $WorktreePath)
    $Project = [IO.Path]::GetRelativePath($WorktreePath, $projectPath).Replace('\', '/')
    if ($Project -like '../*' -or [IO.Path]::IsPathRooted($Project) -or [IO.Path]::GetExtension($Project) -ne '.csproj') {
        throw 'Local-container focused runs require a .csproj inside the worktree.'
    }
}

$engine = Get-Command -Name docker -CommandType Application -ErrorAction SilentlyContinue
if (-not $engine) {
    $engine = Get-Command -Name podman -CommandType Application -ErrorAction SilentlyContinue
}
if (-not $engine) { throw 'The local-container adapter requires Docker or Podman on PATH.' }
$containerProjectsFile = if ($ProjectsFile) { "/results/$([IO.Path]::GetFileName($ProjectsFile))" }
$dotnetArguments = Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ProjectsFile $containerProjectsFile `
    -ResultsDirectory '/results/trx' -Configuration $Configuration -NoBuild:$NoBuild
$logPath = Join-Path $OutputPath 'test.log'
$git = Get-Command -Name git -CommandType Application -ErrorAction Stop | Select-Object -First 1
$gitPaths = @(& $git -C $WorktreePath rev-parse --path-format=absolute --git-dir --git-common-dir)
if ($LASTEXITCODE -ne 0 -or $gitPaths.Count -ne 2) { throw "'$WorktreePath' is not a git worktree." }
$gitDir = [IO.Path]::GetFullPath($gitPaths[0])
$commonDir = [IO.Path]::GetFullPath($gitPaths[1])
$relativeGitDir = [IO.Path]::GetRelativePath($commonDir, $gitDir).Replace('\', '/')
$containerGitDir = if ($relativeGitDir -eq '.') { '/git' } else { "/git/$relativeGitDir" }

# Snapshot what the developer would commit: tracked plus untracked files, minus ignored
# build output and tracked files deleted in the working tree.
$deleted = @((& $git -C $WorktreePath ls-files --deleted -z) -split "`0" | Where-Object { $_ })
$files = @((& $git -C $WorktreePath ls-files --cached --others --exclude-standard --deduplicate -z) -split "`0" |
    Where-Object { $_ -and $deleted -notcontains $_ })
if ($LASTEXITCODE -ne 0 -or $files.Count -eq 0) { throw "Unable to list the files in '$WorktreePath'." }
$fileList = Join-Path $OutputPath 'source-files.txt'
$snapshot = Join-Path $OutputPath 'source.tar'
[IO.File]::WriteAllLines($fileList, [string[]]$files)
& tar -cf $snapshot -C $WorktreePath -T $fileList
if ($LASTEXITCODE -ne 0) { throw 'Unable to snapshot the worktree for the container.' }

# Only these test projects launch the external Node runtime; other mentions of Node in tests
# exercise parsing or launch configuration without starting it.
$nodeTestProjects = @(
    'BotNexus.Extensions.Channels.SignalR.BlazorClient.Tests.csproj'
    'BotNexus.Extensions.Channels.SignalR.BlazorClient.Mobile.Tests.csproj'
)
$requiresNode = if ($Project -or $ProjectsFile) {
    $selectedProjects = if ($Project) { @($Project) } else { @(Get-Content -LiteralPath $ProjectsFile) }
    @($selectedProjects | Where-Object {
        [IO.Path]::GetFileName($_.Replace('\', '/')) -in $nodeTestProjects
    }).Count -gt 0
}
else {
    $Scope -in @('unit', 'core', 'focused')
}
$nodeBootstrap = if ($requiresNode) {
    'if ! command -v node >/dev/null 2>&1; then ' +
    'apt-get update; DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends nodejs; fi; ' +
    'node --version; '
}

# The container owns /src; .git points at the read-only metadata mount, and safe.directory
# accepts host-owned metadata under the container's root user. It is written to system config
# because git's local transport strips GIT_CONFIG_COUNT before spawning upload-pack.
$bootstrap = 'set -e; ' + $nodeBootstrap +
    'git config --system --add safe.directory "*"; mkdir -p /src; ' +
    'tar -xf /results/source.tar -C /src; ' +
    'printf "gitdir: %s\n" "$BOTNEXUS_GITDIR" > /src/.git; cd /src; exec dotnet "$@"'
try {
    & $engine run --rm -v "${OutputPath}:/results" -v "${commonDir}:/git:ro" `
        -e "BOTNEXUS_GITDIR=$containerGitDir" `
        mcr.microsoft.com/dotnet/sdk:10.0 sh -c $bootstrap sh @dotnetArguments *>&1 |
        Tee-Object -LiteralPath $logPath | Out-Host
}
finally {
    Remove-Item -LiteralPath $snapshot, $fileList -Force -ErrorAction SilentlyContinue
}$exitCode = $LASTEXITCODE
$trxDirectory = Join-Path $OutputPath 'trx'
$trxPaths = @(Get-ChildItem -LiteralPath $trxDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -LogPath $logPath -ValidationComplete ($exitCode -eq 0)
