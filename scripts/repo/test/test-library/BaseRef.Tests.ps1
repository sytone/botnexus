#Requires -Modules Pester
# Regression coverage for issue #2785: the impacted set was computed from a two-dot diff
# against an unfetched `origin/main`. In one session a 7-commit-stale base turned a true
# 10-file diff into a 26-file one spanning projects the branch never touched.
#
# The base ref must resolve to the MERGE-BASE, so commits landing on the base after the fork
# point cannot enter the change set, and staleness is reported rather than silent. Everything
# runs against real temporary git repositories.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'BaseRef.psm1') -Force

    $script:Scratch = Join-Path ([IO.Path]::GetTempPath()) ("bn2785-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $script:Scratch -Force | Out-Null
    function Invoke-Git {
        param([string]$RepoRoot, [string[]]$Arguments)
        $out = & git -C $RepoRoot @Arguments 2>&1
        if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed: $out" }
        return ($out | Out-String).Trim()
    }

    # Builds an origin repo plus a clone whose branch forked BEFORE two later commits landed
    # on origin/main. That is the exact shape of the observed 7-commits-behind checkout.
    function New-ForkedRepoPair {
        $origin = Join-Path $script:Scratch ("origin-" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $origin -Force | Out-Null
        Invoke-Git $origin @('init', '--initial-branch=main', '--quiet') | Out-Null
        Invoke-Git $origin @('config', 'user.email', 'test@example.com') | Out-Null
        Invoke-Git $origin @('config', 'user.name', 'Test') | Out-Null
        Set-Content -LiteralPath (Join-Path $origin 'base.txt') -Value 'base' -Encoding utf8
        Invoke-Git $origin @('add', '-A') | Out-Null
        Invoke-Git $origin @('commit', '-m', 'base', '--quiet') | Out-Null

        $clone = Join-Path $script:Scratch ("clone-" + [Guid]::NewGuid().ToString('N'))
        Invoke-Git $script:Scratch @('clone', '--quiet', $origin, $clone) | Out-Null
        Invoke-Git $clone @('config', 'user.email', 'test@example.com') | Out-Null
        Invoke-Git $clone @('config', 'user.name', 'Test') | Out-Null

        # Branch work in the clone: touches exactly one file.
        Invoke-Git $clone @('checkout', '-q', '-b', 'feature') | Out-Null
        Set-Content -LiteralPath (Join-Path $clone 'branch-only.txt') -Value 'branch' -Encoding utf8
        Invoke-Git $clone @('add', '-A') | Out-Null
        Invoke-Git $clone @('commit', '-m', 'branch change', '--quiet') | Out-Null

        # Unrelated commits land on origin/main AFTER the fork point.
        foreach ($n in 1..2) {
            Set-Content -LiteralPath (Join-Path $origin "unrelated-$n.txt") -Value "u$n" -Encoding utf8
            Invoke-Git $origin @('add', '-A') | Out-Null
            Invoke-Git $origin @('commit', '-m', "unrelated $n", '--quiet') | Out-Null
        }

        return [pscustomobject]@{ Origin = $origin; Clone = $clone }
    }
}

AfterAll {
    Remove-Module BaseRef -Force -ErrorAction SilentlyContinue
    if (Test-Path $script:Scratch) { Remove-Item $script:Scratch -Recurse -Force -ErrorAction SilentlyContinue }
}

Describe 'Resolve-BotNexusValidationBaseRef (#2785 stale base ref / two-dot diff)' {

    It 'resolves the merge-base, not the base tip, when the base has moved on' {
        $pair = New-ForkedRepoPair
        $resolved = Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'origin/main'

        # After the fetch, origin/main carries two commits the branch never saw.
        $resolved.BaseCommit | Should -Not -Be $resolved.MergeBase
        $resolved.BehindCount | Should -Be 2
        $resolved.IsStale | Should -BeTrue
    }

    It 'computes a change set containing ONLY the branch file when diffed from the merge-base' {
        # This is the assertion that encodes the observed 26-files-vs-10-files inflation.
        $pair = New-ForkedRepoPair
        $resolved = Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'origin/main'

        # The @() must wrap the WHOLE pipeline: `@(git ...) | Where-Object` unwraps back to a
        # scalar when exactly one path survives the filter, and reading .Count off a scalar
        # string is a terminating error under Set-StrictMode.
        $fromMergeBase = @(@(& git -C $pair.Clone diff --name-only $resolved.MergeBase HEAD) | Where-Object { $_ })
        $fromTip = @(@(& git -C $pair.Clone diff --name-only $resolved.BaseCommit HEAD) | Where-Object { $_ })

        $fromMergeBase | Should -Be @('branch-only.txt')
        # The two-dot diff against the tip drags in the unrelated base commits - the defect.
        $fromTip.Count | Should -BeGreaterThan $fromMergeBase.Count
        $fromTip | Should -Contain 'unrelated-1.txt'
    }

    It 'fetches the remote-tracking base ref so the impacted set is not computed from a cache' {
        $pair = New-ForkedRepoPair
        # Before the guard runs, the clone's origin/main is the pre-fork commit.
        $before = (& git -C $pair.Clone rev-parse 'origin/main').Trim()

        $resolved = Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'origin/main'

        $resolved.Fetched | Should -BeTrue
        $resolved.BaseCommit | Should -Not -Be $before
    }

    It 'does not fetch, but still measures staleness, when -NoFetch is supplied' {
        $pair = New-ForkedRepoPair
        $before = (& git -C $pair.Clone rev-parse 'origin/main').Trim()

        $resolved = Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'origin/main' -NoFetch

        $resolved.Fetched | Should -BeFalse
        $resolved.BaseCommit | Should -Be $before
        # The unfetched cache still resolves - it is simply reported honestly.
        $resolved.MergeBase | Should -Be $before
    }

    It 'does not attempt a fetch for a local ref, and reports it as not stale' {
        $pair = New-ForkedRepoPair
        $resolved = Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'HEAD'

        $resolved.Fetched | Should -BeFalse
        $resolved.BehindCount | Should -Be 0
        $resolved.IsStale | Should -BeFalse
    }

    It 'throws rather than guessing when the base ref cannot be resolved at all' {
        $pair = New-ForkedRepoPair
        { Resolve-BotNexusValidationBaseRef -RepoRoot $pair.Clone -BaseRef 'origin/nonexistent-branch' } |
            Should -Throw '*cannot be resolved*'
    }
}
