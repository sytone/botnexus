BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1') -DisableNameChecking
    . (Join-Path $PSScriptRoot 'test-library/Policy.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/local/Adapter.ps1')
    Set-Item Function:Invoke-LocalTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    . (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1')
    Set-Item Function:Invoke-LocalContainerTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    . (Join-Path $PSScriptRoot 'test-adapters/remote-container/Adapter.ps1')
    Set-Item Function:Invoke-AzureContainerTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    . (Join-Path $PSScriptRoot 'test-adapters/sandbox/Adapter.ps1')
    Set-Item Function:Invoke-WindowsSandboxTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    $matrixPath = Join-Path $PSScriptRoot 'test-library/CoreCapabilityMatrix.ps1'
    if (Test-Path -LiteralPath $matrixPath) { . $matrixPath }
    $tokens = $null; $parseErrors = $null
    $runnerPath = Join-Path ($PSScriptRoot | Split-Path -Parent | Split-Path -Parent) 'infra/buildtest/runner/RunnerTimeout.ps1'
    $runnerAst = [Management.Automation.Language.Parser]::ParseFile($runnerPath, [ref]$tokens, [ref]$parseErrors)
    $script:boundedFixtureProcess = $runnerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-BoundedProcess'
    }, $true).Body.GetScriptBlock()
    $qualificationAst = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $PSScriptRoot 'test-adapters/remote-container/RunnerReleaseCompatibility.psm1'), [ref]$tokens, [ref]$parseErrors)
    foreach ($definition in $qualificationAst.FindAll({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -in @('Assert-RunnerReleasePath', 'Get-RunnerReleaseInputDigest')
    }, $true)) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    function Invoke-BoundedProcess {
        param([string]$FilePath, [string[]]$ArgumentList, [string]$LogPath, [int]$TimeoutSeconds, [string]$WorkingDirectory)
        throw "Fixture must mock process execution: $FilePath ($($ArgumentList -join ' ')), $LogPath, $TimeoutSeconds, $WorkingDirectory."
    }
    function Invoke-TestEngine {
        param([string[]]$Arguments, [int]$Budget)
        throw "Fixture must mock engine execution: $($Arguments -join ' '), $Budget."
    }
}

Describe 'Target folder dispatch' {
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
        $root = Join-Path $PSScriptRoot 'test-adapters'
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

Describe 'Target adapter boundaries' {
    BeforeEach {
        $script:adapterRequest = [pscustomobject]@{
            version = 1; runId = 'fixture-run'; scope = 'core'; target = 'local'; project = ''; filter = ''; buildOnly = $true
            candidate = [pscustomobject]@{ head = 'head'; fingerprint = 'source'; sourceSnapshot = [pscustomobject]@{ digest = 'digest' } }
        }
        $script:adapterResult = Get-EmptyUnifiedTestResult $adapterRequest
        $script:adapterOutput = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory($adapterOutput) | Out-Null
    }

    It 'returns accepted build-only evidence without a test process' {
        Mock Invoke-BoundedProcess {
            Set-Content -LiteralPath (Join-Path $adapterOutput 'build.log') -Value 'mock build succeeded'
            [pscustomobject]@{ ExitCode = 0; TimedOut = $false }
        }
        Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30
        { Assert-UnifiedTestResult -Request $adapterRequest -Result $adapterResult } | Should -Not -Throw
        Should -Invoke Invoke-BoundedProcess -Times 1 -ParameterFilter { $ArgumentList[0] -eq 'build' }
        $adapterResult.tests.isComplete | Should -BeFalse
        $adapterResult.completion.processExited | Should -BeTrue
    }

    It 'preserves a build failure rather than fabricating test success' {
        Mock Invoke-BoundedProcess { [pscustomobject]@{ ExitCode = 42; TimedOut = $false } }
        Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30
        $adapterResult.status | Should -Be 'failed'
        $adapterResult.exitCode | Should -Be 42
        $adapterResult.tests.isComplete | Should -BeFalse
    }

    It 'distinguishes build timeout from ordinary failure' {
        Mock Invoke-BoundedProcess { [pscustomobject]@{ ExitCode = 1; TimedOut = $true } }
        Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30
        $adapterResult.status | Should -Be 'timed-out'
        $adapterResult.exitCode | Should -Be 124
    }

    It 'starts a bounded child in the explicit candidate directory' {
        $log = Join-Path $TestDrive 'working-directory.log'
        $run = & $boundedFixtureProcess -FilePath pwsh -ArgumentList @('-NoProfile', '-Command', '[Environment]::CurrentDirectory') `
            -LogPath $log -TimeoutSeconds 30 -WorkingDirectory $TestDrive
        $run.ExitCode | Should -Be 0
        (Get-Content -LiteralPath $log -Raw).Trim() | Should -Be ([IO.Path]::GetFullPath($TestDrive))
    }

    It 'uses independent focused discovery instead of the post-run XML total' {
        $adapterRequest.buildOnly = $false
        $adapterRequest.scope = 'focused'
        $adapterRequest.project = 'scripts/repo/UnifiedTesting.Tests.ps1'
        $adapterResult = Get-EmptyUnifiedTestResult $adapterRequest
        Mock Assert-LocalTestSafety {}
        Mock Invoke-BoundedProcess {
            Set-Content -LiteralPath (Join-Path $adapterOutput 'focused.xml') -Value '<test-results total="1"><test-case result="Success"/></test-results>'
            [pscustomobject]@{ version = 1; runId = $adapterRequest.runId; candidateFingerprint = $adapterRequest.candidate.fingerprint; expectedCases = 2 } |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $adapterOutput 'focused-discovery.json')
            [pscustomobject]@{ ExitCode = 0; TimedOut = $false }
        }
        Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30
        { Assert-UnifiedTestResult -Request $adapterRequest -Result $adapterResult } | Should -Throw '*case*'
    }

    It 'accepts positive integral discovery evidence read from JSON' {
        $adapterRequest.buildOnly = $false
        $adapterRequest.scope = 'focused'
        $adapterRequest.project = 'scripts/repo/UnifiedTesting.Tests.ps1'
        $adapterResult = Get-EmptyUnifiedTestResult $adapterRequest
        Mock Assert-LocalTestSafety {}
        Mock Invoke-BoundedProcess {
            Set-Content -LiteralPath (Join-Path $adapterOutput 'focused.xml') -Value '<test-results total="1"><test-case result="Success"/></test-results>'
            [pscustomobject]@{ version = 1; runId = $adapterRequest.runId; candidateFingerprint = $adapterRequest.candidate.fingerprint; expectedCases = 1 } |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $adapterOutput 'focused-discovery.json')
            [pscustomobject]@{ ExitCode = 0; TimedOut = $false }
        }
        Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30
        { Assert-UnifiedTestResult -Request $adapterRequest -Result $adapterResult } | Should -Not -Throw
        $adapterResult.completion.expectedCases | Should -Be 1
    }

    It 'forwards an explicit Sandbox selection through the compatibility gate' {
        $capture = Join-Path $TestDrive 'gate-selection.json'
        $delegate = Join-Path $TestDrive 'local-delegate.ps1'
        Set-Content -LiteralPath $delegate -Value (@'
param([string]$WorktreePath, [string]$BaseRef, [string]$Mode, [string]$Target, [string]$SandboxToolchainPath)
@{ target = $Target; toolchain = $SandboxToolchainPath; mode = $Mode } |
    ConvertTo-Json | Set-Content -LiteralPath '__CAPTURE__'
exit 0
'@.Replace('__CAPTURE__', $capture.Replace("'", "''")))
        $root = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent
        $toolchain = Join-Path $TestDrive 'offline-tools'
        $run = & $boundedFixtureProcess -FilePath pwsh -ArgumentList @(
            '-NoProfile', '-File', (Join-Path $PSScriptRoot 'Invoke-PreCommitValidation.ps1'),
            '-WorktreePath', $root, '-ValidationMode', 'local', '-Target', 'sandbox',
            '-SandboxToolchainPath', $toolchain, '-LocalValidationScript', $delegate
        ) -LogPath (Join-Path $TestDrive 'gate.log') -TimeoutSeconds 30
        $run.ExitCode | Should -Be 0
        $selection = Get-Content -LiteralPath $capture -Raw | ConvertFrom-Json
        $selection.target | Should -Be 'sandbox'
        $selection.toolchain | Should -Be $toolchain
        $selection.mode | Should -Be 'strict'
    }

    It 'blocks Windows Sandbox without claiming container equivalence' {
        { Invoke-WindowsSandboxTestAdapter -Result $adapterResult -Options @{} } | Should -Throw '*Windows Sandbox*'
        $adapterResult.status | Should -Be 'blocked'
        $adapterResult.execution.qualified | Should -BeFalse
    }

    It 'forwards an explicit noncertifying lane without using a legacy receipt' {
        $capture = Join-Path $TestDrive 'core-lane-selection.json'
        $delegate = Join-Path $TestDrive 'core-lane-delegate.ps1'
        Set-Content -LiteralPath $delegate -Value (@'
param([string]$WorktreePath, [string]$BaseRef, [string]$Scope, [string]$CoreLane, [string]$Target, [string]$SandboxToolchainPath)
@{ scope = $Scope; lane = $CoreLane; target = $Target } |
    ConvertTo-Json | Set-Content -LiteralPath '__CAPTURE__'
exit 0
'@.Replace('__CAPTURE__', $capture.Replace("'", "''")))
        $root = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent
        $run = & $boundedFixtureProcess -FilePath pwsh -ArgumentList @(
            '-NoProfile', '-File', (Join-Path $PSScriptRoot 'Invoke-PreCommitValidation.ps1'),
            '-WorktreePath', $root, '-ValidationMode', 'local', '-Target', 'sandbox', '-CoreLane', 'windows',
            '-UnifiedTestingScript', $delegate
        ) -LogPath (Join-Path $TestDrive 'core-lane-gate.log') -TimeoutSeconds 30
        $run.ExitCode | Should -Be 0
        $selection = Get-Content -LiteralPath $capture -Raw | ConvertFrom-Json
        $selection.lane | Should -Be 'windows'
        $selection.scope | Should -Be 'core'
        $selection.target | Should -Be 'sandbox'
    }

    It 'maps only run-owned Sandbox inputs and evidence with escaped paths' {
        $runRoot = Join-Path $TestDrive 'artifacts/testing/run & fixture'
        [xml]$configuration = Get-WindowsSandboxConfiguration -Root $TestDrive -RunRoot $runRoot -TimeoutSeconds 30
        $folders = @($configuration.Configuration.MappedFolders.MappedFolder)
        $folders.Count | Should -Be 2
        $folders[0].HostFolder | Should -Be (Join-Path $runRoot 'payload')
        $folders[0].ReadOnly | Should -Be 'true'
        $folders[1].HostFolder | Should -Be (Join-Path $runRoot 'sandbox-evidence')
        $folders[1].ReadOnly | Should -Be 'false'
        $configuration.Configuration.Networking | Should -Be 'Disable'
        $configuration.Configuration.ClipboardRedirection | Should -Be 'Disable'
    }

    It 'refuses Sandbox mapping roots outside task-owned artifacts' {
        { Get-WindowsSandboxConfiguration -Root $TestDrive -RunRoot (Join-Path $TestDrive 'live-home') -TimeoutSeconds 30 } |
            Should -Throw '*run-owned*'
    }

    It 'refuses an artifact reparse point into host state' {
        Mock Test-Path { $true }
        Mock Get-Item { [pscustomobject]@{ Attributes = [IO.FileAttributes]::ReparsePoint } }
        { Get-WindowsSandboxConfiguration -Root $TestDrive -RunRoot (Join-Path $TestDrive 'artifacts/testing/run') -TimeoutSeconds 30 } |
            Should -Throw '*reparse*'
    }

    It 'rejects a live network adapter in Sandbox readiness proof' {
        $proof = [pscustomobject]@{
            version = 1; runId = $adapterRequest.runId; head = $adapterRequest.candidate.head
            digest = $adapterRequest.candidate.sourceSnapshot.digest; verified = $true
            guestUser = 'WDAGUtilityAccount'; networkAdaptersUp = 1
        }
        { Assert-WindowsSandboxReady -Request $adapterRequest -Proof $proof } | Should -Throw '*network*'
    }

    It 'does not select the implicit container engine connection' {
        { Invoke-LocalContainerTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput `
            -TimeoutSeconds 30 -Options @{ ContainerEngine = 'podman'; ContainerConnection = ''; ContainerImage = 'test-image' } } | Should -Throw '*explicit*'
    }

    It 'does not downgrade an unsupported Azure focused selection to CORE' {
        $adapterRequest.scope = 'focused'
        $adapterRequest.buildOnly = $false
        { Invoke-AzureContainerTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput `
            -TimeoutSeconds 30 -Options @{ BaseRef = 'origin/main' } } | Should -Throw '*does not support*'
        $adapterResult.tests.isComplete | Should -BeFalse
    }

    It 'attempts every owned cleanup even when the first container removal fails' {
        $tokens = $null; $parseErrors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1'), [ref]$tokens, [ref]$parseErrors)
        $cleanup = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.TryStatementAst] -and $null -ne $node.Finally
        }, $true).Finally
        $cleanupScript = [scriptblock]::Create(($cleanup.Statements | ForEach-Object { $_.Extent.Text }) -join "`n")
        $variables = [Collections.Generic.List[Management.Automation.PSVariable]]@(
            [Management.Automation.PSVariable]::new('testCreated', $true)
            [Management.Automation.PSVariable]::new('buildCreated', $true)
            [Management.Automation.PSVariable]::new('imageCreated', $true)
            [Management.Automation.PSVariable]::new('name', 'fixture-test')
            [Management.Automation.PSVariable]::new('buildName', 'fixture-build')
            [Management.Automation.PSVariable]::new('builtImage', 'fixture-image')
            [Management.Automation.PSVariable]::new('payload', $TestDrive)
            [Management.Automation.PSVariable]::new('Request', $adapterRequest)
            [Management.Automation.PSVariable]::new('Result', $adapterResult)
        )
        $adapterResult.status = 'completed'
        Mock Invoke-TestEngine {
            if ($Arguments[0] -eq 'rm' -and $Arguments[-1] -eq 'fixture-test') { throw 'mock removal failure' }
        }
        Mock Remove-Item {}

        { $cleanupScript.InvokeWithContext($null, $variables) } | Should -Throw '*mock removal failure*'
        Should -Invoke Invoke-TestEngine -Times 1 -ParameterFilter { $Arguments[0] -eq 'rm' -and $Arguments[-1] -eq 'fixture-build' }
        Should -Invoke Invoke-TestEngine -Times 1 -ParameterFilter { $Arguments[0] -eq 'rmi' -and $Arguments[-1] -eq 'fixture-image' }
        $adapterResult.status | Should -Be 'failed'
    }
}

Describe 'Required CORE capability coverage' {
    BeforeEach {
        $script:coverageLanes = @(
            [pscustomobject]@{ coreLane = 'windows'; runId = 'windows-run'; executionId = 'sandbox-windows'; cases = @(
                [pscustomobject]@{ key = 'portable'; className = 'PortableTests'; method = 'Works'; outcome = 'Passed' }
                [pscustomobject]@{ key = 'windows'; className = 'ExecToolTests'; method = 'WindowsCmdResolution'; outcome = 'Passed' }
                [pscustomobject]@{ key = 'provider'; className = 'BotNexus.Integration.ProviderTests.GitHubModelsIntegrationTests'; method = 'Completion'; outcome = 'NotExecuted' }
                [pscustomobject]@{ key = 'title'; className = 'BotNexus.Integration.ProviderTests.AutoTitleRealLlmIntegrationTests'; method = 'Title'; outcome = 'NotExecuted' }
            ) }
            [pscustomobject]@{ coreLane = 'linux'; runId = 'linux-run'; executionId = 'container-linux'; cases = @(
                [pscustomobject]@{ key = 'portable'; className = 'PortableTests'; method = 'Works'; outcome = 'Passed' }
                [pscustomobject]@{ key = 'windows'; className = 'ExecToolTests'; method = 'WindowsCmdResolution'; outcome = 'NotExecuted' }
                [pscustomobject]@{ key = 'provider'; className = 'BotNexus.Integration.ProviderTests.GitHubModelsIntegrationTests'; method = 'Completion'; outcome = 'NotExecuted' }
                [pscustomobject]@{ key = 'title'; className = 'BotNexus.Integration.ProviderTests.AutoTitleRealLlmIntegrationTests'; method = 'Title'; outcome = 'NotExecuted' }
            ) }
            [pscustomobject]@{ coreLane = 'provider'; runId = 'provider-run'; executionId = 'azure-provider'; cases = @(
                [pscustomobject]@{ key = 'portable'; className = 'PortableTests'; method = 'Works'; outcome = 'Passed' }
                [pscustomobject]@{ key = 'windows'; className = 'ExecToolTests'; method = 'WindowsCmdResolution'; outcome = 'NotExecuted' }
                [pscustomobject]@{ key = 'provider'; className = 'BotNexus.Integration.ProviderTests.GitHubModelsIntegrationTests'; method = 'Completion'; outcome = 'Passed' }
                [pscustomobject]@{ key = 'title'; className = 'BotNexus.Integration.ProviderTests.AutoTitleRealLlmIntegrationTests'; method = 'Title'; outcome = 'Passed' }
            ) }
        )
    }

    It 'closes every required case while retaining raw skipped rows' {
        $coverage = Get-CoreCapabilityCoverage -Lanes $coverageLanes
        $coverage.requiredCases | Should -Be 4
        $coverage.coveredCases | Should -Be 4
        $coverage.rawSkipped | Should -Be 6
    }

    It 'retains skipped execution counts separately from unique covered obligations' {
        foreach ($lane in $coverageLanes) {
            $passed = @($lane.cases | Where-Object outcome -EQ Passed).Count
            $lane | Add-Member -NotePropertyName result -NotePropertyValue ([pscustomobject]@{
                tests = [pscustomobject]@{ total = 4; executed = $passed; passed = $passed; failed = 0; skipped = 4 - $passed; fixtureFailures = 0 }
                rawTests = [pscustomobject]@{ total = 4; passed = $passed; failed = 0; skipped = 4 - $passed; other = 0 }
                completion = [pscustomobject]@{ expectedProjects = @('One.Tests') }
            })
            $lane | Add-Member -NotePropertyName path -NotePropertyValue "$($lane.coreLane).json"
        }
        Mock Import-CoreMatrixLane { $coverageLanes | Where-Object { "$($_.coreLane).json" -eq $Path } }
        $request = [pscustomobject]@{
            version = 1; runId = 'matrix'; scope = 'core'; target = 'capability-matrix'; project = ''; filter = ''
            buildOnly = $false; candidate = $null
        }
        $result = Get-EmptyUnifiedTestResult $request
        Invoke-CoreCapabilityMatrix -Paths @('windows.json', 'linux.json', 'provider.json') -Request $request -Result $result -Root $TestDrive -OutputPath $TestDrive
        $result.tests.total | Should -Be 12
        $result.tests.passed | Should -Be 6
        $result.tests.skipped | Should -Be 6
        $result.execution.coveredCases | Should -Be 4
        (Get-Content (Join-Path $TestDrive 'case-coverage.json') -Raw | ConvertFrom-Json).rawSkipped | Should -Be 6
    }

    It 'does not certify a missing provider lane' {
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes[0..1] } | Should -Throw '*required*lane*'
    }

    It 'does not reuse one execution as independent lanes' {
        $coverageLanes[2].runId = $coverageLanes[1].runId
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*execution*'
    }

    It 'does not relabel one provider execution with different facade run identifiers' {
        $coverageLanes[2].executionId = $coverageLanes[1].executionId
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*execution*'
    }

    It 'rejects required coverage that never passed' {
        $coverageLanes[2].cases[3].outcome = 'NotExecuted'
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*uncovered*'
    }

    It 'cannot launder an actual failure with a passing counterpart' {
        $coverageLanes[0].cases[0].outcome = 'Failed'
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*failure*'
    }

    It 'requires provider cases to pass in the approved provider lane' {
        $coverageLanes[0].cases[2].outcome = 'Passed'
        $coverageLanes[2].cases[2].outcome = 'NotExecuted'
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*uncovered*'
    }

    It 'rejects duplicate case identities rather than inflating coverage' {
        $coverageLanes[0].cases += $coverageLanes[0].cases[0]
        { Get-CoreCapabilityCoverage -Lanes $coverageLanes } | Should -Throw '*duplicate*case*'
    }
}

Describe 'CORE lane evidence import' {
    BeforeAll {
        $script:laneFixtureXml = [Text.StringBuilder]::new('<TestRun><Results>')
        $definitions = [Text.StringBuilder]::new('<TestDefinitions>')
        for ($index = 0; $index -lt 12000; $index++) {
            [void]$laneFixtureXml.Append("<UnitTestResult testId=`"$index`" testName=`"Case$index`" outcome=`"Passed`"/>")
            [void]$definitions.Append("<UnitTest id=`"$index`" storage=`"C:\source\tests\One.Tests\bin\Debug\net10.0\One.Tests.dll`"><TestMethod className=`"PortableTests`" name=`"Case$index`"/></UnitTest>")
        }
        [void]$laneFixtureXml.Append('</Results>')
        [void]$laneFixtureXml.Append($definitions.ToString()).Append('</TestDefinitions><ResultSummary><Counters total="12000" executed="12000" passed="12000" failed="0" error="0" timeout="0" aborted="0" notExecuted="0" notRunnable="0" inconclusive="0"/></ResultSummary></TestRun>')
    }

    BeforeEach {
        $script:laneDirectory = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory($laneDirectory) | Out-Null
        $script:laneRequest = [pscustomobject]@{
            version = 1; runId = 'import-run'; coreLane = 'windows'; scope = 'core'; target = 'sandbox'
            project = ''; filter = ''; buildOnly = $false
            candidate = [pscustomobject]@{ head = 'head'; baseRef = 'origin/main'; baseCommit = 'base'; tree = 'tree'; fingerprint = 'fingerprint'; sourceSnapshot = [pscustomobject]@{ digest = 'digest' } }
        }
        $script:laneEvidence = Get-EmptyUnifiedTestResult $laneRequest
        $laneEvidence.status = 'completed'; $laneEvidence.exitCode = 0
        $laneEvidence.build = [pscustomobject]@{ status = 'passed'; exitCode = 0 }
        $laneEvidence.tests = [pscustomobject]@{ total = 12000; executed = 12000; passed = 12000; failed = 0; skipped = 0; fixtureFailures = 0; isComplete = $true; failureReason = $null }
        $laneEvidence.rawTests = [pscustomobject]@{ total = 12000; passed = 12000; failed = 0; skipped = 0; other = 0 }
        $laneEvidence.completion.processExited = $true
        $laneEvidence.completion.expectedProjects = @('One.Tests')
        $laneEvidence.completion.completedProjects = @('One.Tests')
        $laneEvidence.completion.completedCases = 12000
        $laneEvidence.skipPolicy.accepted = $true
        $laneEvidence.execution = [pscustomobject]@{ qualified = $true; proofPath = 'sandbox-ready.json' }
        Set-Content -LiteralPath (Join-Path $laneDirectory 'tests.trx') -Value $laneFixtureXml.ToString()
        [pscustomobject]@{ version = 1; runId = 'import-run'; head = 'head'; digest = 'digest'; verified = $true; guestUser = 'WDAGUtilityAccount'; networkAdaptersUp = 0 } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $laneDirectory 'sandbox-ready.json')
        $laneEvidence.evidence = @('tests.trx', 'sandbox-ready.json')
        $laneEvidence.evidenceHashes = @(foreach ($name in $laneEvidence.evidence) {
            [pscustomobject]@{ path = $name; sha256 = (Get-FileHash (Join-Path $laneDirectory $name)).Hash }
        })
        $script:laneResultPath = Join-Path $laneDirectory 'result.json'
        $script:laneSourceRoot = $PSScriptRoot | Split-Path -Parent | Split-Path -Parent
        Mock Get-ExpectedTestProjects { @('One.Tests') }
    }

    It 'recomputes expected projects, counts and case identities from retained evidence' {
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        $imported = Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot
        $imported.cases.Count | Should -Be 12000
        $imported.cases[0].className | Should -Be 'PortableTests'
    }

    It 'matches case identity across Windows storage casing and Linux separators' {
        $windows = Join-Path $laneDirectory 'windows.trx'
        $linux = Join-Path $laneDirectory 'linux.trx'
        $xml = '<TestRun><TestDefinitions><UnitTest id="one" storage="__STORAGE__"><TestMethod className="PortableTests" name="Works"/></UnitTest></TestDefinitions><Results><UnitTestResult testId="one" testName="PortableTests.Works" outcome="Passed"/></Results></TestRun>'
        Set-Content -LiteralPath $windows -Value $xml.Replace('__STORAGE__', 'c:\source\one.tests.dll')
        Set-Content -LiteralPath $linux -Value $xml.Replace('__STORAGE__', '/source/One.Tests.dll')
        $windowsCase = @(Get-CoreMatrixCase -Paths @($windows))[0]
        $linuxCase = @(Get-CoreMatrixCase -Paths @($linux))[0]
        $windowsCase.key | Should -BeExactly $linuxCase.key
    }

    It 'rejects changed evidence bytes before interpreting case coverage' {
        Add-Content -LiteralPath (Join-Path $laneDirectory 'tests.trx') -Value '<changed/>'
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        { Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot } | Should -Throw '*hash*'
    }

    It 'rejects another candidate even if its raw cases pass' {
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        $laneRequest.candidate.fingerprint = 'different'
        { Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot } | Should -Throw '*candidate mismatch*'
    }

    It 'rejects incomplete process evidence even when raw cases pass' {
        $laneEvidence.completion.timedOut = $true
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        { Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot } | Should -Throw '*completion*'
    }

    It 'requires actual Sandbox qualification rather than a windows lane label' {
        $laneEvidence.execution.qualified = $false
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        { Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot } | Should -Throw '*qualified*Sandbox*'
    }

    It 'requires retained operator-qualified proof for a provider lane' {
        $laneEvidence.coreLane = 'provider'; $laneEvidence.target = 'remote-container'
        $laneEvidence.execution = [pscustomobject]@{ operatingSystem = 'linux'; receiptPath = 'absent-receipt.json'; providerResultPath = 'absent-provider.json' }
        $laneEvidence | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $laneResultPath
        { Import-CoreMatrixLane -Path $laneResultPath -Request $laneRequest -Root $laneSourceRoot } | Should -Throw '*qualified Azure*'
    }
}

Describe 'Unified testing safety' {
    It 'binds adapter execution input <Path> to operator qualification' -ForEach @(
        @{ Path = 'scripts/repo/test-adapters/local/Adapter.ps1' }
        @{ Path = 'scripts/repo/test-library/Worker.ps1' }
        @{ Path = 'scripts/repo/test-adapters/local/Safety.psd1' }
    ) {
        $root = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory((Split-Path -Parent (Join-Path $root $Path))) | Out-Null
        Set-Content -LiteralPath (Join-Path $root 'global.json') -Value '{}'
        $path = Join-Path $root $Path
        Set-Content -LiteralPath $path -Value '# initial execution input'
        $before = Get-RunnerReleaseInputDigest -Root $root
        Set-Content -LiteralPath $path -Value '# changed execution input'
        (Get-RunnerReleaseInputDigest -Root $root) | Should -Not -Be $before
    }

    It 'rejects <Scope> platform execution on the host' -ForEach @(
        @{ Scope = 'core' }
        @{ Scope = 'full' }
    ) {
        { Assert-TestRequest -Scope $Scope -Target local -Project '' -Filter '' } | Should -Throw '*isolation*'
    }

    It 'permits build-only checks on every target' -ForEach @(
        @{ Target = 'local' }
        @{ Target = 'local-container' }
        @{ Target = 'sandbox' }
        @{ Target = 'remote-container' }
    ) {
        { Assert-TestRequest -Scope core -Target $Target -Project '' -Filter '' -BuildOnly } | Should -Not -Throw
    }

    It 'does not confuse a focused gateway filter with host safety' {
        { Assert-TestRequest -Scope focused -Target local -Project 'tests/gateway/Gateway.Tests.csproj' -Filter 'FullyQualifiedName=One.Test' } |
            Should -Throw '*source-reviewed*'
    }

    It 'requires a project for focused execution' {
        { Assert-TestRequest -Scope focused -Target local-container -Project '' -Filter '' } | Should -Throw '*project*'
    }

    It 'rejects a project outside the candidate: <Project>' -ForEach @(
        @{ Project = '../outside.Tests.csproj' }
        @{ Project = '..\outside.Tests.csproj' }
        @{ Project = 'C:\outside.Tests.csproj' }
        @{ Project = '/outside.Tests.csproj' }
    ) {
        { Assert-TestRequest -Scope focused -Target local-container -Project $Project -Filter '' -BuildOnly } |
            Should -Throw '*source path*'
    }

    It 'does not silently narrow CORE with a filter' {
        { Assert-TestRequest -Scope core -Target local-container -Project '' -Filter 'One.Test' } | Should -Throw '*focused*'
    }

    It 'does not route a provider lane onto an unqualified local target' {
        { Assert-TestRequest -Scope core -Target local-container -Project '' -Filter '' -CoreLane provider } | Should -Throw '*lane/target*'
    }

    It 'rejects unqualified local script content' {
        { Assert-LocalTestSafety -Root $PSScriptRoot -Project 'not-reviewed.Tests.ps1' } | Should -Throw
    }

    It 'rejects an empty local safety qualification rather than accepting unchecked code' {
        $root = Join-Path $TestDrive 'empty-qualification'
        [IO.Directory]::CreateDirectory((Join-Path $root 'scripts/repo/test-adapters/local')) | Out-Null
        Set-Content -LiteralPath (Join-Path $root 'scripts/repo/test-adapters/local/Safety.psd1') -Value '@{ Version = 1; Files = @() }'
        { Assert-LocalTestSafety -Root $root -Project 'scripts/repo/UnifiedTesting.Tests.ps1' } | Should -Throw '*qualification*'
    }

    It 'rejects an arbitrary container mount' {
        { Assert-TestContainer -Inspection ([pscustomobject]@{
            Mounts = @([pscustomobject]@{ Source = 'live-home' })
            HostConfig = [pscustomobject]@{ NetworkMode = 'none'; Privileged = $false; PidMode = ''; IpcMode = 'private' }
        }) } | Should -Throw '*mount*'
    }

    It 'rejects host gateway network access' {
        { Assert-TestContainer -Inspection ([pscustomobject]@{
            Mounts = @()
            HostConfig = [pscustomobject]@{ NetworkMode = 'host'; Privileged = $false; PidMode = ''; IpcMode = 'private' }
        }) } | Should -Throw '*network*'
    }

    It 'accepts a mount-free network-isolated container' {
        { Assert-TestContainer -Inspection ([pscustomobject]@{
            Mounts = @()
            HostConfig = [pscustomobject]@{ NetworkMode = 'none'; Privileged = $false; PidMode = ''; IpcMode = 'private' }
        }) } | Should -Not -Throw
    }
}

Describe 'Unified result acceptance' {
    BeforeEach {
        $request = [pscustomobject]@{
            version = 1; runId = 'run-one'; scope = 'core'; target = 'local-container'
            project = ''; filter = ''; buildOnly = $false
            candidate = [pscustomobject]@{ head = 'head-one'; fingerprint = 'candidate-one'; sourceSnapshot = [pscustomobject]@{ digest = 'source-one' } }
        }
        $script:result = [pscustomobject]@{
            version = 1; runId = 'run-one'; scope = 'core'; target = 'local-container'
            project = ''; filter = ''; buildOnly = $false; candidate = $request.candidate
            status = 'completed'; exitCode = 0; build = [pscustomobject]@{ status = 'passed'; exitCode = 0 }
            tests = [pscustomobject]@{ total = 12000; executed = 12000; passed = 12000; failed = 0; skipped = 0; fixtureFailures = 0; isComplete = $true; failureReason = $null }
            rawTests = [pscustomobject]@{ total = 12000; passed = 12000; failed = 0; skipped = 0; other = 0 }
            completion = [pscustomobject]@{
                processExited = $true; timedOut = $false; cancelled = $false
                expectedProjects = @('One.Tests'); completedProjects = @('One.Tests'); unfinishedProjects = @()
                expectedCases = $null; completedCases = 12000
            }
            skipPolicy = [pscustomobject]@{ accepted = $true }
            evidence = @('results.trx', 'completion.json')
        }
    }

    It 'accepts a complete CORE result at the existing floor' {
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Not -Throw
    }

    It 'rejects a collapsed CORE run' {
        $result.tests.total = 11999
        $result.tests.executed = 11999
        $result.tests.passed = 11999
        $result.rawTests.total = 11999
        $result.rawTests.passed = 11999
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*12000*'
    }

    It 'rejects a stale <Field> identity' -ForEach @(
        @{ Field = 'runId' }
        @{ Field = 'target' }
        @{ Field = 'filter' }
        @{ Field = 'scope' }
    ) {
        $result.$Field = 'wrong'
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*identity*'
    }

    It 'rejects source identity drift' {
        $result.candidate = [pscustomobject]@{ head = 'head-one'; fingerprint = 'wrong'; sourceSnapshot = [pscustomobject]@{ digest = 'source-one' } }
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*candidate*'
    }

    It 'rejects success without process completion' {
        $result.completion.processExited = $false
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*completion*'
    }

    It 'rejects incomplete process evidence for a build-only result' {
        $request.buildOnly = $true
        $result.buildOnly = $true
        $result.completion.processExited = $false
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*completion*'
    }

    It 'reads terminal rows independently of aggregate TRX counters' {
        $path = Join-Path $TestDrive 'raw-outcomes.trx'
        Set-Content -LiteralPath $path -Value @'
<TestRun xmlns="urn:fixture"><Results>
<UnitTestResult outcome="Passed"/>
<UnitTestResult outcome="Failed"/>
<UnitTestResult outcome="NotExecuted"/>
<UnitTestResult outcome="Unknown"/>
</Results></TestRun>
'@
        $raw = Get-TrxCaseSummary -Paths @($path)
        $raw.total | Should -Be 4
        $raw.passed | Should -Be 1
        $raw.failed | Should -Be 1
        $raw.skipped | Should -Be 1
        $raw.other | Should -Be 1
    }

    It 'rejects success without every requested project' {
        $result.completion.completedProjects = @()
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*project*'
    }

    It 'rejects success-shaped timeout evidence' {
        $result.completion.timedOut = $true
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*completion*'
    }

    It 'rejects cancellation even when counters pass' {
        $result.completion.cancelled = $true
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*completion*'
    }

    It 'rejects missing evidence' {
        $result.evidence = @()
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*evidence*'
    }

    It 'rejects unapproved skips' {
        $result.skipPolicy.accepted = $false
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*skip*'
    }

    It 'rejects deliberate skips even when an adapter approves <Scope> evidence' -ForEach @(
        @{ Scope = 'core' }
        @{ Scope = 'full' }
        @{ Scope = 'focused' }
    ) {
        $request.scope = $Scope
        $result.scope = $Scope
        $result.tests.executed = 11999
        $result.tests.passed = 11999
        $result.tests.skipped = 1
        $result.rawTests.passed = 11999
        $result.rawTests.skipped = 1
        $result.completion.expectedCases = 12000
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*skip*'
    }

    It 'retains declared missing capabilities only in an explicit noncertifying lane' {
        $request | Add-Member -NotePropertyName coreLane -NotePropertyValue 'windows'
        $result | Add-Member -NotePropertyName coreLane -NotePropertyValue 'windows'
        $request.target = 'sandbox'; $result.target = 'sandbox'
        $result.tests.executed = 11999; $result.tests.passed = 11999; $result.tests.skipped = 1
        $result.rawTests.passed = 11999; $result.rawTests.skipped = 1
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Not -Throw
    }

    It 'rejects focused discovery mismatch' {
        $request.scope = 'focused'
        $result.scope = 'focused'
        $result.completion.expectedCases = 12001
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*case*'
    }

    It 'rejects a raw NotExecuted row hidden by aggregate counters' {
        $result.rawTests.passed = 11999
        $result.rawTests.skipped = 1
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*raw*'
    }

    It 'rejects raw failure rows hidden by aggregate counters' {
        $result.rawTests.passed = 11999
        $result.rawTests.failed = 1
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*raw*'
    }

    It 'rejects an unknown raw terminal outcome' {
        $result.rawTests.other = 1
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*raw*'
    }
}
