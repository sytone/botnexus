BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'ValidationSteps.psm1') -Force
}

Describe 'Bounded cooperative lock acquisition' {
    It 'honours an explicit wait bound without extending it to a mode default' {
        $path = Join-Path $TestDrive 'bounded.lock'
        $holder = Get-BotNexusValidationLock -TimeoutSeconds 0 -LockPath $path
        $holder.Acquired | Should -BeTrue
        try {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $blocked = Get-BotNexusValidationLock -TimeoutSeconds 1 -LockPath $path
            $clock.Stop()
            $blocked.Acquired | Should -BeFalse
            $clock.Elapsed.TotalSeconds | Should -BeGreaterOrEqual 1
            $clock.Elapsed.TotalSeconds | Should -BeLessThan 30
            $blocked.Path | Should -Be $path
            $blocked.Owner.Pid | Should -Be $PID
            $blocked.OwnerState | Should -Be 'Alive'
            $blocked.WaitedSeconds | Should -BeGreaterOrEqual 1
        }
        finally {
            Remove-BotNexusValidationLock -Lock $holder
        }
    }

    It 'makes a single acquisition attempt when the bound is explicitly zero' {
        $path = Join-Path $TestDrive 'immediate.lock'
        $holder = Get-BotNexusValidationLock -TimeoutSeconds 0 -LockPath $path
        $holder.Acquired | Should -BeTrue
        try {
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $blocked = Get-BotNexusValidationLock -TimeoutSeconds 0 -LockPath $path
            $clock.Stop()
            $blocked.Acquired | Should -BeFalse
            $clock.Elapsed.TotalSeconds | Should -BeLessThan 5
            $blocked.Owner.Pid | Should -Be $PID
        }
        finally {
            Remove-BotNexusValidationLock -Lock $holder
        }
    }
}
