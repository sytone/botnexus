#Requires -Modules Pester

# Offline coverage for the remote-container adapter helpers: no Azure, gateway or test host.
# The payload is round-tripped through the same SourceSnapshot.psm1 restore the runner image uses.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'RemoteContainer.psm1') -Force
    Import-Module (Join-Path $PSScriptRoot 'SourceSnapshot.psm1') -Force

    $script:Scratch = Join-Path ([IO.Path]::GetTempPath()) ('bn-remote-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($script:Scratch) | Out-Null
    $script:SavedEnvironment = @{}
    Get-ChildItem Env: | Where-Object { $_.Name -match '^(GIT_|HOME$|XDG_CONFIG_HOME$)' } | ForEach-Object {
        $script:SavedEnvironment[$_.Name] = $_.Value
        Remove-Item "Env:$($_.Name)"
    }
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = Join-Path $script:Scratch 'no-config'
    $env:GIT_TERMINAL_PROMPT = '0'
    $env:GIT_AUTHOR_NAME = $env:GIT_COMMITTER_NAME = 'Snapshot Fixture'
    $env:GIT_AUTHOR_EMAIL = $env:GIT_COMMITTER_EMAIL = 'snapshot@example.com'

    function Invoke-GitFixture([string[]]$Arguments) {
        $output = & git @Arguments 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Fixture git failed: $output" }
        $output
    }

    # Mirrors the runner image: unpack the payload, clone the bundle, then restore and verify
    # the exact tree from workspace.zip against the manifest.
    function Restore-Payload([string]$Payload, [string]$Area) {
        $unpacked = Join-Path $Area 'unpacked'
        [IO.Directory]::CreateDirectory($unpacked) | Out-Null
        & tar -xzf $Payload -C $unpacked
        if ($LASTEXITCODE -ne 0) { throw 'Payload extraction failed.' }
        $restored = Join-Path $Area 'restored'
        Invoke-GitFixture @('clone', '--quiet', (Join-Path $unpacked 'repository.bundle'), $restored) | Out-Null
        $manifest = Get-Content -LiteralPath (Join-Path $unpacked 'source-manifest.json') -Raw | ConvertFrom-Json
        $proof = Restore-SourceSnapshot -Root $restored -Archive (Join-Path $unpacked 'workspace.zip') -Manifest $manifest -RunId 'fixture-run'
        [pscustomobject]@{ Root = $restored; Proof = $proof }
    }
}

AfterAll {
    Get-ChildItem Env: | Where-Object { $_.Name -match '^(GIT_|HOME$|XDG_CONFIG_HOME$)' } | ForEach-Object { Remove-Item "Env:$($_.Name)" }
    foreach ($entry in $script:SavedEnvironment.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
    Remove-Item -LiteralPath $script:Scratch -Recurse -Force -ErrorAction SilentlyContinue
}

Describe 'New-RemoteSourcePayload' {
    BeforeEach {
        $script:Area = Join-Path $script:Scratch ([Guid]::NewGuid().ToString('N'))
        $script:Repo = Join-Path $script:Area 'repo'
        [IO.Directory]::CreateDirectory($script:Repo) | Out-Null
        Invoke-GitFixture @('-C', $script:Repo, 'init', '-b', 'main') | Out-Null
        [IO.File]::WriteAllText((Join-Path $script:Repo 'deleted-staged.md'), 'remove me')
        [IO.File]::WriteAllText((Join-Path $script:Repo 'keep.md'), 'keep me')
        Invoke-GitFixture @('-C', $script:Repo, 'add', '--all') | Out-Null
        Invoke-GitFixture @('-C', $script:Repo, 'commit', '-m', 'fixture base') | Out-Null
        $script:Work = Join-Path $script:Area 'work'
        [IO.Directory]::CreateDirectory($script:Work) | Out-Null
    }

    It 'round-trips deletions, renames, additions, modifications and portable names without a push' {
        Remove-Item -LiteralPath (Join-Path $script:Repo 'deleted-staged.md')
        Invoke-GitFixture @('-C', $script:Repo, 'mv', 'keep.md', 'renamed.md') | Out-Null
        [IO.File]::WriteAllText((Join-Path $script:Repo 'renamed.md'), "modified`r`nbytes")
        foreach ($name in @('staged.md', 'space name.md', 'café.md', '-leading.md', '[brackets].md')) {
            [IO.File]::WriteAllText((Join-Path $script:Repo $name), $name)
        }
        Invoke-GitFixture @('-C', $script:Repo, 'add', '--', 'staged.md') | Out-Null

        $manifest = New-RemoteSourcePayload -RepoRoot $script:Repo -WorkRoot $script:Work -Destination (Join-Path $script:Work 'payload.tar.gz')
        $restored = Restore-Payload (Join-Path $script:Work 'payload.tar.gz') $script:Area

        $restored.Proof.digest | Should -Be $manifest.digest
        Test-Path -LiteralPath (Join-Path $restored.Root 'deleted-staged.md') | Should -BeFalse
        Test-Path -LiteralPath (Join-Path $restored.Root 'keep.md') | Should -BeFalse
        [IO.File]::ReadAllText((Join-Path $restored.Root 'renamed.md')) | Should -Be "modified`r`nbytes"
        foreach ($name in @('staged.md', 'space name.md', 'café.md', '-leading.md', '[brackets].md')) {
            [IO.File]::ReadAllText((Join-Path $restored.Root $name)) | Should -Be $name
        }
    }

    It 'packs exactly the four inputs the runner image expects' {
        New-RemoteSourcePayload -RepoRoot $script:Repo -WorkRoot $script:Work -Destination (Join-Path $script:Work 'payload.tar.gz') | Out-Null
        $listed = @(& tar -tzf (Join-Path $script:Work 'payload.tar.gz'))
        $listed | Should -Be @('repository.bundle', 'workspace.zip', 'source-manifest.json', 'SourceSnapshot.psm1')
    }

    It 'rejects index links' {
        $blob = (Invoke-GitFixture @('-C', $script:Repo, 'rev-parse', 'HEAD:keep.md')).Trim()
        Invoke-GitFixture @('-C', $script:Repo, 'update-index', '--add', '--cacheinfo', "120000,$blob,link") | Out-Null
        { New-RemoteSourcePayload -RepoRoot $script:Repo -WorkRoot $script:Work -Destination (Join-Path $script:Work 'p.tar.gz') } | Should -Throw '*Unsupported*'
    }

    It 'rejects unsafe manifest path <path>' -ForEach @(
        @{ path = '../escape' }, @{ path = '/absolute' }, @{ path = 'C:/drive' }, @{ path = 'a\b' },
        @{ path = '.git/config' }, @{ path = 'a/../b' }, @{ path = 'a//b' }, @{ path = "bad`nname" }, @{ path = 'a/.git/config' }
    ) {
        { Assert-SourceSnapshotPath $path } | Should -Throw '*Unsafe*'
    }

    It 'fails a restore whose tree was tampered after capture' {
        $manifest = New-RemoteSourcePayload -RepoRoot $script:Repo -WorkRoot $script:Work -Destination (Join-Path $script:Work 'payload.tar.gz')
        $restored = Restore-Payload (Join-Path $script:Work 'payload.tar.gz') $script:Area
        [IO.File]::WriteAllText((Join-Path $restored.Root 'extra.md'), 'extra')
        { Assert-SourceSnapshot -Root $restored.Root -Manifest $manifest } | Should -Throw
    }
}

Describe 'Assert-SourceSnapshotResult' {
    BeforeEach {
        $script:Result = [pscustomobject]@{
            runId = 'run-1'; mode = 'playwright'; exitCode = 0
            sourceSnapshot = [pscustomobject]@{ version = 1; digest = 'abc'; runId = 'run-1'; verified = $true }
            tests = [pscustomobject]@{ total = 10; executed = 10; passed = 10; failed = 0; skipped = 0; fixtureFailures = 0; isComplete = $true; failureReason = $null }
        }
    }

    It 'accepts a result that proves the uploaded source and complete tests' {
        { Assert-SourceSnapshotResult -Result $script:Result -Digest 'abc' -RunId 'run-1' -Mode 'playwright' } | Should -Not -Throw
    }

    It 'rejects a result for different source' {
        { Assert-SourceSnapshotResult -Result $script:Result -Digest 'other' -RunId 'run-1' -Mode 'playwright' } | Should -Throw '*Source proof*'
    }

    It 'rejects inconsistent test counters' {
        $script:Result.tests.executed = 11
        { Assert-SourceSnapshotResult -Result $script:Result -Digest 'abc' -RunId 'run-1' -Mode 'playwright' } | Should -Throw
    }
}

Describe 'Move-RemoteArtifacts' {
    It 'flattens the run-id prefix so result.json and TRX files sit in the destination' {
        $staging = Join-Path $script:Scratch ('staging-' + [Guid]::NewGuid().ToString('N'))
        $results = Join-Path $staging 'run-1/test-results'
        [IO.Directory]::CreateDirectory($results) | Out-Null
        [IO.File]::WriteAllText((Join-Path $staging 'run-1/result.json'), '{}')
        [IO.File]::WriteAllText((Join-Path $results 'a.trx'), '<TestRun />')
        $destination = Join-Path $script:Scratch ('out-' + [Guid]::NewGuid().ToString('N'))

        Move-RemoteArtifacts -StagingRoot $staging -RunId 'run-1' -Destination $destination | Should -Be $destination

        Test-Path -LiteralPath (Join-Path $destination 'result.json') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $destination 'test-results/a.trx') | Should -BeTrue
        Test-Path -LiteralPath (Join-Path $destination 'run-1') | Should -BeFalse
    }
}
