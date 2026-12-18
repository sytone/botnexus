Describe 'Public facade adapter dispatch' {
    BeforeAll {
        $tokens = $null; $errors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot '../test.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count) { throw 'The public testing facade has parser errors.' }
        $options = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$options'
        }, $true)
        $command = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Invoke-TestAdapter'
        }, $true)
        if ($null -eq $options -or $null -eq $command) { throw 'The facade lost its common adapter dispatch.' }
        $dispatch = [scriptblock]::Create($options.Extent.Text + "`n" + $command.Extent.Text)
        $execution = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.TryStatementAst]
        }, $true)
        if ($null -eq $execution) { throw 'The facade lost its execution boundary.' }
        $facadeExecution = [scriptblock]::Create($execution.Extent.Text)
        function Invoke-TestAdapter {
            param($Request, $Result, [string]$Root, [string]$OutputPath, [int]$TimeoutSeconds, [hashtable]$Options)
            throw 'The fixture must mock adapter execution.'
        }
    }

    BeforeEach {
        $request = [pscustomobject]@{ scope = 'core'; target = 'sandbox'; coreLane = 'windows' }
        $result = [pscustomobject]@{}
        $repoRoot = $TestDrive; $OutputPath = $TestDrive; $TimeoutSeconds = 30
        $BaseRef = 'HEAD'; $ContainerEngine = 'podman'; $ContainerConnection = ''
        $ContainerImage = ''; $SandboxToolchainPath = Join-Path $TestDrive 'offline-tools'
        Mock Invoke-TestAdapter {}
    }

    It 'forwards an explicit Sandbox selection through the public facade' {
        . $dispatch
        Should -Invoke Invoke-TestAdapter -Times 1 -Exactly -ParameterFilter {
            $Request.target -ceq 'sandbox' -and $Options.SandboxToolchainPath -ceq $SandboxToolchainPath -and
            $Root -ceq $TestDrive -and $TimeoutSeconds -eq 30
        }
    }

    It 'forwards an explicit noncertifying lane directly to its selected adapter' {
        . $dispatch
        Should -Invoke Invoke-TestAdapter -Times 1 -Exactly -ParameterFilter {
            $Request.coreLane -ceq 'windows' -and $Request.scope -ceq 'core' -and $Request.target -ceq 'sandbox'
        }
    }

    It 'defaults to an isolated target rather than host execution' {
        $targetParameter = @($ast.ParamBlock.Parameters | Where-Object { $_.Name.VariablePath.UserPath -ceq 'Target' })
        $targetParameter.Count | Should -Be 1
        $targetParameter[0].DefaultValue.SafeGetValue() | Should -Be 'local-container'
    }

    It 'fails closed without falling back when the selected remote adapter fails' {
        $CoreLaneResultPath = @(); $Scope = 'focused'; $Target = 'remote-container'
        $Project = 'fixture.csproj'; $Filter = ''; $BuildOnly = $false; $CoreLane = ''
        $request = [pscustomobject]@{ project = $Project; target = $Target }
        $result = [pscustomobject]@{ status = 'blocked'; exitCode = 1; failureReason = $null }
        $adapter = Join-Path $TestDrive 'fake-adapter.ps1'
        Set-Content -LiteralPath $adapter -Value '# mocked adapter'
        Mock Assert-TestRequest {}
        Mock Get-TestAdapterPath { $adapter }
        Mock Invoke-TestAdapter { throw 'remote unavailable' }

        . $facadeExecution

        Should -Invoke Get-TestAdapterPath -Times 1 -Exactly -ParameterFilter { $Target -ceq 'remote-container' }
        Should -Invoke Invoke-TestAdapter -Times 1 -Exactly -ParameterFilter { $Request.target -ceq 'remote-container' }
        $result.status | Should -Be 'blocked'
        $result.exitCode | Should -Be 1
        $result.failureReason | Should -Be 'remote unavailable'
        (Get-Content -LiteralPath (Join-Path $OutputPath 'result.json') -Raw | ConvertFrom-Json).exitCode | Should -Be 1
    }

    It 'preserves a failed remote result without executing a local adapter' {
        $CoreLaneResultPath = @(); $Scope = 'focused'; $Target = 'remote-container'
        $Project = 'fixture.csproj'; $Filter = ''; $BuildOnly = $false; $CoreLane = ''
        $request = [pscustomobject]@{ project = $Project; target = $Target }
        $result = [pscustomobject]@{ status = 'blocked'; exitCode = 1; failureReason = $null }
        $adapter = Join-Path $TestDrive 'fake-adapter.ps1'
        Set-Content -LiteralPath $adapter -Value '# mocked adapter'
        Mock Assert-TestRequest {}
        Mock Get-TestAdapterPath { $adapter }
        Mock Invoke-TestAdapter { $Result.status = 'failed'; $Result.exitCode = 42 }
        Mock Assert-UnifiedTestResult { throw 'remote execution failed' }

        . $facadeExecution

        Should -Invoke Get-TestAdapterPath -Times 1 -Exactly -ParameterFilter { $Target -ceq 'remote-container' }
        Should -Invoke Invoke-TestAdapter -Times 1 -Exactly -ParameterFilter { $Request.target -ceq 'remote-container' }
        $result.status | Should -Be 'failed'
        $result.exitCode | Should -Be 42
        (Get-Content -LiteralPath (Join-Path $OutputPath 'result.json') -Raw | ConvertFrom-Json).exitCode | Should -Be 42
    }
}
