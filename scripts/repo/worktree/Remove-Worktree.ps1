<#
.SYNOPSIS
    Removes a BotNexus git worktree and, optionally, its branch - without retry
    storms or unsafe branch deletion.

.DESCRIPTION
    Command-line entry point for WorktreeRemoval.psm1. Retries transient Windows
    file locks boundedly, reclaims only stale worktree locks whose owner is dead,
    and deletes the branch only after the worktree is verifiably gone (issues
    #2104, #2409). Emits the outcome record as JSON and exits 1 when the worktree
    was not removed, so callers cannot proceed as if it had been.

.PARAMETER WorktreePath
    The linked worktree to remove. Relative paths resolve against the current
    directory.

.PARAMETER RepoRoot
    The repository's main checkout. Defaults to the main checkout of the
    repository containing the current directory.

.PARAMETER DeleteBranch
    Also delete the worktree's branch after a successful removal. Use after the
    branch's PR has merged; squash-merged branches are deleted with `git branch -D`.

.PARAMETER Force
    Remove the worktree even when it has uncommitted changes.

.EXAMPLE
    pwsh -NoProfile -File scripts/repo/worktree/Remove-Worktree.ps1 -WorktreePath ../botnexus-wt-5253 -DeleteBranch

    After the PR for issue 5253 merged: remove its worktree and branch.

.EXAMPLE
    pwsh -NoProfile -File scripts/repo/worktree/Remove-Worktree.ps1 -WorktreePath ../botnexus-wt-5253

    Remove the worktree but keep the branch, for example to resume it later in a new worktree.

.OUTPUTS
    JSON outcome record: removed, reclaimed, locked, absent or error.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$WorktreePath,
    [string]$RepoRoot,
    [switch]$DeleteBranch,
    [switch]$Force
)

Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'WorktreeRemoval.psm1') -Force -DisableNameChecking

$cwd = (Get-Location).ProviderPath
$WorktreePath = [IO.Path]::GetFullPath($WorktreePath, $cwd)
if (-not $RepoRoot) {
    $commonDir = git -C $cwd rev-parse --path-format=absolute --git-common-dir
    if ($LASTEXITCODE -ne 0) { throw "Not inside a git repository: $cwd. Pass -RepoRoot." }
    $RepoRoot = Split-Path -Parent $commonDir
}
$RepoRoot = [IO.Path]::GetFullPath($RepoRoot, $cwd)

$result = Remove-WorktreeSafely -RepoRoot $RepoRoot -WorktreePath $WorktreePath -DeleteBranch:$DeleteBranch -Force:$Force
$result | ConvertTo-Json -Depth 6

# Issue #2409: fail loudly. A caller that swallows non-acquisition would proceed unprotected.
if ($result.outcome -eq 'locked' -or $result.outcome -eq 'error') {
    $ownerState = if ($result.ContainsKey('ownerState')) { $result.ownerState } else { 'None' }
    Write-Error "Remove-WorktreeSafely did not remove the worktree: outcome='$($result.outcome)' ownerState='$ownerState'."
    exit 1
}
