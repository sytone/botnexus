<#
.SYNOPSIS
Runs BotNexus tests in an ephemeral local container.
.DESCRIPTION
Uses Docker when it is on PATH, otherwise Podman. The engine must be able to mount the
checkout and the run's results directory. Invoke this adapter through Invoke-Tests.ps1.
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
$containerProjectsFile = if ($ProjectsFile) { "/results/$([IO.Path]::GetFileName($ProjectsFile))" }
$dotnetArguments = Get-BotNexusTestArguments -Scope $Scope -Project $Project -Filter $Filter -ProjectsFile $containerProjectsFile `
    -ResultsDirectory '/results/trx' -Configuration $Configuration -NoBuild:$NoBuild
$logPath = Join-Path $OutputPath 'test.log'
$mounts = @('-v', "${WorktreePath}:/src", '-v', "${OutputPath}:/results")

# A linked worktree's .git file holds a host path that does not exist in the container, which
# breaks every test that shells out to git. Mount the shared git directory read-only and overlay
# .git with a pointer to the container path. Read the files directly so git need not be on PATH.
$dotGit = Join-Path $WorktreePath '.git'
if (Test-Path -LiteralPath $dotGit -PathType Leaf) {
    $pointer = (Get-Content -LiteralPath $dotGit -Raw).Trim()
    if ($pointer -notmatch '^gitdir:\s*(.+)$') { throw "Unrecognised .git file in '$WorktreePath'." }
    $gitDir = [IO.Path]::GetFullPath($Matches[1].Trim(), $WorktreePath)
    $commonDir = $gitDir
    $commonFile = Join-Path $gitDir 'commondir'
    if (Test-Path -LiteralPath $commonFile -PathType Leaf) {
        $commonDir = [IO.Path]::GetFullPath((Get-Content -LiteralPath $commonFile -Raw).Trim(), $gitDir)
    }
    $relativeGitDir = [IO.Path]::GetRelativePath($commonDir, $gitDir).Replace('\', '/')
    $containerGitDir = if ($relativeGitDir -eq '.') { '/git' } else { "/git/$relativeGitDir" }
    $gitFile = Join-Path $OutputPath 'container.git'
    Set-Content -LiteralPath $gitFile -Value "gitdir: $containerGitDir" -Encoding utf8NoBOM
    $mounts += @('-v', "${commonDir}:/git:ro", '-v', "${gitFile}:/src/.git:ro")
}

# The container runs as root over host-owned files, which git otherwise rejects as dubious ownership.
$gitSafety = @('-e', 'GIT_CONFIG_COUNT=1', '-e', 'GIT_CONFIG_KEY_0=safe.directory', '-e', 'GIT_CONFIG_VALUE_0=*')
& $engine run --rm @mounts @gitSafety `
    -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet @dotnetArguments *>&1 |
    Tee-Object -LiteralPath $logPath | Out-Host
$exitCode = $LASTEXITCODE
$trxDirectory = Join-Path $OutputPath 'trx'
$trxPaths = @(Get-ChildItem -LiteralPath $trxDirectory -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)

New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode ([int]$exitCode) `
    -OutputPath $OutputPath -TrxPaths $trxPaths -LogPath $logPath -ValidationComplete ($exitCode -eq 0)
