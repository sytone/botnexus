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
}
