BeforeAll {
    $script:repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
    Import-Module (Join-Path $script:repository 'scripts/repo/test-library/Testing.psm1') -DisableNameChecking
    $script:releaseModule = Import-Module (Join-Path $script:repository 'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1') -Force -PassThru
}

Describe 'Canonical testing entry point and adapter layout' {
    It 'has one public facade without retired gate or selector wrappers' {
        Test-Path -LiteralPath (Join-Path $script:repository 'scripts/repo/test.ps1') | Should -BeTrue
        foreach ($name in @('Invoke-PreCommitValidation.ps1', 'Invoke-LocalValidation.ps1', 'Get-ValidationMode.ps1', 'ValidationReceipt.psm1')) {
            Test-Path -LiteralPath (Join-Path $script:repository "scripts/repo/$name") | Should -BeFalse
        }
    }

    It 'resolves only target directories and a common adapter entry script' {
        $root = Join-Path $script:repository 'scripts/repo/test-adapters'
        @(Get-ChildItem -LiteralPath $root -File).Count | Should -Be 0
        foreach ($target in 'local', 'local-container', 'sandbox', 'remote-container') {
            Get-TestAdapterPath -Target $target | Should -Be (Join-Path $root "$target/Adapter.ps1")
        }
    }

    It 'invalidates qualification when nested adapter safety policy changes' {
        $root = Join-Path $TestDrive 'candidate'
        $path = Join-Path $root 'scripts/repo/test-adapters/local/Safety.psd1'
        [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
        [IO.File]::WriteAllText($path, '@{ Version = 1 }')
        $before = & $script:releaseModule { param($root) Get-RunnerReleaseInputDigest -Root $root } $root
        [IO.File]::WriteAllText($path, '@{ Version = 2 }')
        $after = & $script:releaseModule { param($root) Get-RunnerReleaseInputDigest -Root $root } $root
        $after | Should -Not -BeExactly $before
    }
}
