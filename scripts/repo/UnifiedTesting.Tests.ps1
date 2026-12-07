BeforeAll {
    . (Join-Path $PSScriptRoot 'TestingPolicy.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/Local.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/LocalContainer.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/AzureContainer.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/WindowsSandbox.ps1')
    $tokens = $null; $parseErrors = $null
    $runnerPath = Join-Path ($PSScriptRoot | Split-Path -Parent | Split-Path -Parent) 'infra/buildtest/runner/RunnerTimeout.ps1'
    $runnerAst = [Management.Automation.Language.Parser]::ParseFile($runnerPath, [ref]$tokens, [ref]$parseErrors)
    $script:boundedFixtureProcess = $runnerAst.Find({
        param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-BoundedProcess'
    }, $true).Body.GetScriptBlock()
    $qualificationAst = [Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $PSScriptRoot 'RunnerReleaseCompatibility.psm1'), [ref]$tokens, [ref]$parseErrors)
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
        { Invoke-WindowsSandboxTestAdapter -Result $adapterResult } | Should -Throw '*Windows Sandbox*'
        $adapterResult.status | Should -Be 'blocked'
        $adapterResult.execution.qualified | Should -BeFalse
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
            -TimeoutSeconds 30 -Engine podman -Connection '' -Image test-image } | Should -Throw '*explicit*'
    }

    It 'does not downgrade an unsupported Azure focused selection to CORE' {
        $adapterRequest.scope = 'focused'
        $adapterRequest.buildOnly = $false
        { Invoke-AzureContainerTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput `
            -TimeoutSeconds 30 -BaseRef origin/main } | Should -Throw '*does not support*'
        $adapterResult.tests.isComplete | Should -BeFalse
    }

    It 'attempts every owned cleanup even when the first container removal fails' {
        $tokens = $null; $parseErrors = $null
        $ast = [Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot 'test-adapters/LocalContainer.ps1'), [ref]$tokens, [ref]$parseErrors)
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

Describe 'Unified testing safety' {
    It 'binds adapter execution input <Path> to operator qualification' -ForEach @(
        @{ Path = 'scripts/repo/test-adapters/LegacyImpacted.ps1' }
        @{ Path = 'scripts/repo/test-adapters/ContainerWorker.ps1' }
        @{ Path = 'scripts/repo/LocalTestSafety.psd1' }
    ) {
        $root = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory((Join-Path $root 'scripts/repo/test-adapters')) | Out-Null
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

    It 'rejects unqualified local script content' {
        { Assert-LocalTestSafety -Root $PSScriptRoot -Project 'not-reviewed.Tests.ps1' } | Should -Throw
    }

    It 'rejects an empty local safety qualification rather than accepting unchecked code' {
        $root = Join-Path $TestDrive 'empty-qualification'
        [IO.Directory]::CreateDirectory((Join-Path $root 'scripts/repo')) | Out-Null
        Set-Content -LiteralPath (Join-Path $root 'scripts/repo/LocalTestSafety.psd1') -Value '@{ Version = 1; Files = @() }'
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
