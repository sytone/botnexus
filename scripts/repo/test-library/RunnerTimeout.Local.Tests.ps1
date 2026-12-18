BeforeAll {
    $script:repository = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent | Split-Path -Parent
    . (Join-Path $repository 'infra/buildtest/runner/RunnerTimeout.ps1')
}

Describe 'Standalone runner timeout fixture' {
    It 'passes its deadline, attribution and bounded-process assertions' {
        $fixture = Join-Path $repository 'infra/buildtest/runner/tests/RunnerTimeout.Tests.ps1'
        $log = Join-Path $env:BOTNEXUS_LOCAL_SCRATCH 'runner-timeout.log'
        $pwsh = (Get-Process -Id $PID).Path
        $probeLog = Join-Path $env:BOTNEXUS_LOCAL_SCRATCH 'temp-path.log'
        $probe = Invoke-BoundedProcess -FilePath $pwsh -ArgumentList @('-NoProfile', '-Command', '[IO.Path]::GetTempPath()') `
            -LogPath $probeLog -TimeoutSeconds 30 -WorkingDirectory $repository
        $probe.TimedOut | Should -BeFalse
        $probe.ExitCode | Should -Be 0
        $actualTemp = [IO.Path]::GetFullPath((Get-Content -LiteralPath $probeLog -Raw).Trim()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        $expectedTemp = [IO.Path]::GetFullPath($env:BOTNEXUS_LOCAL_SCRATCH).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        $actualTemp | Should -Be $expectedTemp
        $run = Invoke-BoundedProcess -FilePath $pwsh -ArgumentList @('-NoProfile', '-File', $fixture) `
            -LogPath $log -TimeoutSeconds 180 -WorkingDirectory $repository
        $run.TimedOut | Should -BeFalse
        $run.ExitCode | Should -Be 0
        Get-Content -LiteralPath $log -Raw | Should -Match 'RunnerTimeout\.Tests\.ps1: PASS'
    }
}
