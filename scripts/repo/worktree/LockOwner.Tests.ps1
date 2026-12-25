#Requires -Modules Pester

# Owner-record and liveness coverage for LockOwner.psm1 (issues #2393, #2409). WorktreeRemoval.psm1
# relies on these classifications to decide whether a stranded worktree lock may be reclaimed, so
# a killed owner, a recycled PID and an unreadable record must each be told apart from a live one.

BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'LockOwner.psm1') -Force

    $script:PwshPath = (Get-Process -Id $PID).Path
    $script:Scratch = Join-Path ([IO.Path]::GetTempPath()) ("bn-lockowner-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $script:Scratch -Force | Out-Null

    # Starts a real child process, records its identity, then kills it so the returned PID is
    # genuinely dead - the tombstone state observed in #2393.
    function New-DeadOwner {
        $p = Start-Process -FilePath $script:PwshPath -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 120') -PassThru
        $deadPid = $p.Id
        $start = $p.StartTime.ToUniversalTime().ToString('o')
        $p.Kill()
        $p.WaitForExit(30000) | Out-Null
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while ((Get-Process -Id $deadPid -ErrorAction SilentlyContinue) -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 100
        }
        if (Get-Process -Id $deadPid -ErrorAction SilentlyContinue) {
            throw "Fixture failure: process $deadPid did not exit, the dead-owner test cannot be meaningful."
        }
        [pscustomobject]@{ Pid = $deadPid; StartUtc = $start }
    }
}

AfterAll {
    Remove-Item $script:Scratch -Recurse -Force -ErrorAction SilentlyContinue
}

Describe 'LockOwner owner record' {
    It 'round-trips PID, process start time, machine and timestamp through a lock file' {
        $path = Join-Path $script:Scratch 'owner.lock'
        Set-Content -LiteralPath $path -Value (ConvertTo-BotNexusLockOwnerRecord | ConvertTo-Json -Compress) -NoNewline -Encoding utf8

        $record = Read-BotNexusLockOwner -LockPath $path
        $record.Pid | Should -Be $PID
        $record.Machine | Should -Be ([Environment]::MachineName)
        $record.AcquiredUtc | Should -Not -BeNullOrEmpty
        $expectedStart = (Get-Process -Id $PID).StartTime.ToUniversalTime().ToString('o')
        Get-Content -LiteralPath $path -Raw | Should -Match ([regex]::Escape($expectedStart))
    }

    It 'returns null for a missing or unreadable lock file' {
        Read-BotNexusLockOwner -LockPath (Join-Path $script:Scratch 'missing.lock') | Should -BeNullOrEmpty
        $garbage = Join-Path $script:Scratch 'garbage.lock'
        Set-Content -LiteralPath $garbage -Value 'not json' -Encoding utf8
        Read-BotNexusLockOwner -LockPath $garbage | Should -BeNullOrEmpty
    }
}

Describe 'LockOwner liveness classification' {
    It 'classifies the current process as Alive' {
        Test-BotNexusLockOwnerAlive -Owner (ConvertTo-BotNexusLockOwnerRecord) | Should -Be 'Alive'
    }

    It 'classifies a killed owner as Dead' {
        $dead = New-DeadOwner
        $owner = [pscustomobject]@{ Pid = $dead.Pid; ProcessStartUtc = $dead.StartUtc; Machine = [Environment]::MachineName; AcquiredUtc = (Get-Date).ToUniversalTime().ToString('o') }
        Test-BotNexusLockOwnerAlive -Owner $owner | Should -Be 'Dead'
    }

    It 'classifies a live PID with a mismatched start time as Reused' {
        $owner = [pscustomobject]@{
            Pid             = $PID
            ProcessStartUtc = ((Get-Process -Id $PID).StartTime.ToUniversalTime().AddHours(-6).ToString('o'))
            Machine         = [Environment]::MachineName
            AcquiredUtc     = (Get-Date).ToUniversalTime().ToString('o')
        }
        Test-BotNexusLockOwnerAlive -Owner $owner | Should -Be 'Reused'
    }

    It 'fails closed with Unknown when the record has no usable start time' {
        $owner = [pscustomobject]@{ Pid = $PID; ProcessStartUtc = ''; Machine = [Environment]::MachineName; AcquiredUtc = '' }
        Test-BotNexusLockOwnerAlive -Owner $owner | Should -Be 'Unknown'
    }
}
