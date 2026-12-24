<#
.SYNOPSIS
Runs BotNexus tests in an ephemeral local container.
.DESCRIPTION
Uses Docker when it is on PATH, otherwise Podman. The worktree's tracked and untracked,
non-ignored files are copied into the container as a snapshot, so the container never
writes bin/obj into the host checkout and file-heavy tests avoid the slow host bind mount.
The git directory is mounted read-only for tests that inspect the repository. Invoke this
adapter through Invoke-Tests.ps1.
.EXAMPLE
pwsh -NoProfile -File scripts/repo/test/Invoke-Tests.ps1 -Scope focused -Environment local-container -Project tests/unit/domain/BotNexus.Domain.Tests/BotNexus.Domain.Tests.csproj
Run the domain suite in the local container engine and collect result.json and TRX under artifacts/testing.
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

# The image is tagged by its definition's hash, so it is built once and rebuilt only when the
# Containerfile changes.
$containerfile = Join-Path $PSScriptRoot 'Containerfile'
$image = 'botnexus-test:{0}' -f (Get-FileHash -LiteralPath $containerfile -Algorithm SHA256).Hash.Substring(0, 12).ToLowerInvariant()
& $engine image inspect $image *> $null
if ($LASTEXITCODE -ne 0) {
    & $engine build -t $image -f $containerfile $PSScriptRoot | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Unable to build the test image from $containerfile." }
}
$containerProjectsFile = if ($ProjectsFile) { "/results/$([IO.Path]::GetFileName($ProjectsFile))" }
$selection = @{ Scope = $Scope; Project = $Project; Filter = $Filter; ProjectsFile = $containerProjectsFile
    ResultsDirectory = '/results/trx'; Configuration = $Configuration }
$commands = @(if (-not $NoBuild) { , (Get-BotNexusTestArguments @selection -Build) }) + @(, (Get-BotNexusTestArguments @selection -NoBuild))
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

# The container owns /src; .git points at the read-only metadata mount, and safe.directory
# accepts host-owned metadata under the container's root user. It is written to system config
# because git's local transport strips GIT_CONFIG_COUNT before spawning upload-pack.
$runScript = Join-Path $OutputPath 'run.sh'
$quoted = foreach ($command in $commands) { 'dotnet ' + (($command | ForEach-Object { "'" + ($_ -replace "'", "'\''") + "'" }) -join ' ') }
[IO.File]::WriteAllText($runScript, ((@('set -e', 'git config --system --add safe.directory "*"', 'mkdir -p /src',
    'tar -xf /results/source.tar -C /src', 'printf "gitdir: %s\n" "$BOTNEXUS_GITDIR" > /src/.git', 'cd /src') + $quoted) -join "`n") + "`n")
$containerName = 'botnexus-test-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
try {
    # The NuGet volume persists packages between runs; it holds no host data. Parallel test hosts
    # exceed Podman's default 2048-process cap, which surfaces as OutOfMemoryException and fork EAGAIN.
    & $engine run --rm -v "${OutputPath}:/results" -v "${commonDir}:/git:ro" -v 'botnexus-nuget:/root/.nuget/packages' `
        --name $containerName --pids-limit=-1 -e "BOTNEXUS_GITDIR=$containerGitDir" `
        $image sh /results/run.sh *>&1 |
        Tee-Object -LiteralPath $logPath | Out-Host
    $exitCode = $LASTEXITCODE
}
finally {
    # An interrupted run would otherwise leave the container running; after a normal exit --rm already removed it.
    & $engine rm --force --ignore $containerName *> $null
    Remove-Item -LiteralPath $snapshot, $fileList, $runScript -Force -ErrorAction SilentlyContinue
}
exit [int]$exitCode
