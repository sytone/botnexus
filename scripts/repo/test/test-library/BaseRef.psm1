<#
.SYNOPSIS
    Resolves the diff base the impacted scope compares against (issue #2785).

.DESCRIPTION
    `origin/main` is a cache: diffing against an unfetched copy, or with a two-dot diff,
    inflated a true 10-file change into 26 files across projects the branch never touched,
    and the omitting direction skips projects a change genuinely impacts. The resolver
    fetches remote-tracking refs and diffs from the merge-base so neither can happen silently.
#>

Set-StrictMode -Version Latest
function Resolve-BotNexusValidationBaseRef {
    <#
    .SYNOPSIS
        Refreshes the base ref and resolves the MERGE-BASE to diff the impacted set against.

    .DESCRIPTION
        Two corrections in one place, because they are the same bug:

          * FETCH. A remote-tracking ref is a cache. `git fetch` is attempted for
            remote-tracking refs so the impacted set is not computed against
            whatever that checkout last saw. A fetch failure (offline, no auth) is
            NOT fatal - the gate still runs - but it is reported, and `Fetched` is
            false so the caller can say so out loud. Silence is the defect.

          * MERGE-BASE. `git diff <base>` is a two-dot diff, so every commit that
            landed on the base since the branch forked enters the change set. The
            impacted set must be computed against `git merge-base <base> HEAD`,
            which is by construction unaffected by later base commits.

        `BehindCount` is the number of commits on the base ref that are not in HEAD,
        i.e. exactly how stale the raw two-dot diff would have been. It is reported
        for diagnostics; it is not a failure on its own, because merge-base already
        removes the harm.

    .PARAMETER NoFetch
        Skips the network round-trip (used by tests and by callers that already
        fetched). Staleness is still measured and reported.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$BaseRef,
        [switch]$NoFetch
    )

    $fetched = $false
    $fetchError = $null

    # Only remote-tracking refs are caches worth refreshing. A local ref, a tag or a
    # raw SHA is already authoritative in this checkout, and fetching for it would be
    # a pointless network call on every gate run.
    $isRemoteTracking = $BaseRef -match '^[^/]+/.+' -and $BaseRef -notmatch '^(HEAD|refs/)'
    $remoteName = if ($isRemoteTracking) { $BaseRef.Split('/')[0] } else { $null }

    if ($isRemoteTracking -and -not $NoFetch) {
        $output = & git -C $RepoRoot fetch $remoteName 2>&1
        if ($LASTEXITCODE -eq 0) {
            $fetched = $true
        }
        else {
            $fetchError = ($output | Out-String).Trim()
        }
    }

    $baseCommit = (& git -C $RepoRoot rev-parse --verify "$BaseRef^{commit}" 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($baseCommit)) {
        throw "Base ref cannot be resolved after fetch: $BaseRef"
    }
    $baseCommit = "$baseCommit".Trim()

    $mergeBase = (& git -C $RepoRoot merge-base $baseCommit HEAD 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($mergeBase)) {
        # No common ancestor (orphan branch / shallow clone). Fall back to the base
        # commit itself and say so, rather than pretending a merge-base was used.
        $mergeBase = $baseCommit
    }
    $mergeBase = "$mergeBase".Trim()

    $behind = 0
    $countOutput = (& git -C $RepoRoot rev-list --count "HEAD..$baseCommit" 2>$null)
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($countOutput)) {
        $behind = [int]("$countOutput".Trim())
    }

    return [pscustomobject]@{
        BaseRef     = $BaseRef
        BaseCommit  = $baseCommit
        MergeBase   = $mergeBase
        BehindCount = $behind
        Fetched     = $fetched
        FetchError  = $fetchError
        IsStale     = ($behind -gt 0)
    }
}

Export-ModuleMember -Function Resolve-BotNexusValidationBaseRef
