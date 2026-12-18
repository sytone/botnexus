Describe 'Target folder dispatch' {
    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot 'Testing.psm1') -DisableNameChecking
        Import-Module (Join-Path $PSScriptRoot '../ValidationSteps.psm1') -DisableNameChecking
    }

    It 'does not retain superseded testing entry point <Name>' -ForEach @(
        @{ Name = 'Invoke-PreCommitValidation.ps1' }, @{ Name = 'Invoke-LocalValidation.ps1' },
        @{ Name = 'Get-ValidationMode.ps1' }, @{ Name = 'ValidationReceipt.psm1' }
    ) {
        Test-Path -LiteralPath (Join-Path (Split-Path -Parent $PSScriptRoot) $Name) | Should -BeFalse
    }

    It 'loads <Target> through the same adapter contract' -ForEach @(
        @{ Target = 'local'; ExpectedError = '' }
        @{ Target = 'local-container'; ExpectedError = '*explicit*' }
        @{ Target = 'sandbox'; ExpectedError = '*Windows Sandbox*' }
        @{ Target = 'remote-container'; ExpectedError = '*does not support*' }
    ) {
        $path = Get-TestAdapterPath -Target $Target
        $request = [pscustomobject]@{
            version = 1; runId = 'dispatch'; scope = 'focused'; target = $Target
            project = 'fixture.csproj'; filter = ''; buildOnly = $true
            candidate = [pscustomobject]@{ head = 'head'; fingerprint = 'fingerprint' }
        }
        $result = Get-EmptyUnifiedTestResult $request
        Mock Get-BotNexusValidationLock {
            [pscustomobject]@{ Acquired = $true; Path = 'mock-global-lock'; WaitedSeconds = 0; Owner = $null; OwnerState = 'Free' }
        }
        Mock Remove-BotNexusValidationLock {}
        Mock Invoke-BoundedProcess { [pscustomobject]@{ ExitCode = 0; TimedOut = $false } }
        $invoke = {
            & {
                . $path
                Invoke-TestAdapter -Request $request -Result $result -Root $TestDrive `
                    -OutputPath $TestDrive -TimeoutSeconds 30 -Options @{}
            }
        }
        if ($ExpectedError) { $invoke | Should -Throw $ExpectedError }
        else {
            & $invoke
            $result.status | Should -Be 'completed'
            Should -Invoke Invoke-BoundedProcess -Times 1
            Should -Invoke Get-BotNexusValidationLock -Times 1 -Exactly
            Should -Invoke Remove-BotNexusValidationLock -Times 1 -Exactly
        }
    }

    It 'rejects unknown and escaping target names before loading code: <Target>' -ForEach @(
        @{ Target = 'absent' }
        @{ Target = '../local' }
        @{ Target = '..\local' }
        @{ Target = 'LOCAL' }
    ) {
        { Get-TestAdapterPath -Target $Target } | Should -Throw '*target*'
    }

    It 'keeps adapter imports inside their folder or the shared testing library' {
        $root = Join-Path $PSScriptRoot '../test-adapters'
        foreach ($target in 'local', 'local-container', 'sandbox', 'remote-container') {
            $path = Join-Path $root "$target/Adapter.ps1"
            $tokens = $null; $errors = $null
            $ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
            $errors | Should -BeNullOrEmpty
            $source = $ast.Extent.Text
            $source | Should -Match 'test-library/Testing.psm1'
            $source | Should -Not -Match ("Join-Path\s+\`$Root\s+'scripts/repo/(?!test-adapters/" + [regex]::Escape($target) + "/)")
            $ast.FindAll({
                param($node)
                $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-TestAdapter'
            }, $false).Count | Should -Be 1
        }
    }
}
