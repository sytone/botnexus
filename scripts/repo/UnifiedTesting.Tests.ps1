BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'test-library/Testing.psm1') -DisableNameChecking
    . (Join-Path $PSScriptRoot 'test-library/Policy.ps1')
    . (Join-Path $PSScriptRoot 'test-adapters/local/Adapter.ps1')
    Set-Item Function:Invoke-LocalTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    . (Join-Path $PSScriptRoot 'test-adapters/local-container/Adapter.ps1')
    Set-Item Function:Invoke-LocalContainerTestAdapter (Get-Command Invoke-TestAdapter).ScriptBlock
    Set-Item Function:Get-LocalContainerExecutionId (Get-Command Get-TestAdapterExecutionId).ScriptBlock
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

. (Join-Path $PSScriptRoot 'test-adapters/remote-container/Receipt.Tests.ps1')

Describe 'Worker build dispatch' {
    BeforeAll {
        $tokens = $null; $errors = $null
        $workerAst = [Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot 'test-library/Worker.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count) { throw 'Worker parser errors.' }
        $buildIf = $workerAst.Find({
            param($node)
            $node -is [Management.Automation.Language.IfStatementAst] -and
                $node.Extent.Text.StartsWith("if (`$Phase -eq 'build')")
        }, $true)
        if ($null -eq $buildIf) { throw 'Worker build dispatch is missing.' }
        $workerBuildDispatch = [scriptblock]::Create($buildIf.Extent.Text)
        function Invoke-WorkerCommand {
            param([string]$Name, [string]$Executable, [string[]]$Arguments)
            throw 'The worker dispatch fixture must mock process execution.'
        }
    }

    BeforeEach {
        $Phase = 'build'
        $RestoreConfigPath = 'offline.config'
        $request = [pscustomobject]@{ scope = 'focused'; project = 'tests/domain/Domain.Tests.csproj'; buildOnly = $false }
        $result = [pscustomobject]@{ build = $null; completion = [pscustomobject]@{ processExited = $false }; status = ''; exitCode = 1 }
        Mock Invoke-WorkerCommand {}
    }

    It 'restores and builds only the selected focused project' {
        . $workerBuildDispatch
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'restore' -and $Arguments[1] -eq 'tests/domain/Domain.Tests.csproj' -and $Arguments[2] -eq '--configfile'
        }
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'build' -and $Arguments[1] -eq 'tests/domain/Domain.Tests.csproj' -and $Arguments -contains '--no-restore'
        }
        Should -Invoke Invoke-WorkerCommand -Times 0 -Exactly -ParameterFilter { $Name -in @('tool-restore', 'release-build') }
        $result.build.status | Should -Be 'passed'
    }

    It 'does not restore repository tools for a focused build-only request' {
        $request.buildOnly = $true
        . $workerBuildDispatch
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'restore' }
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'build' }
        Should -Invoke Invoke-WorkerCommand -Times 0 -Exactly -ParameterFilter { $Name -in @('tool-restore', 'release-build') }
    }

    It 'uses the default restore configuration when no offline config is supplied' {
        $RestoreConfigPath = ''
        . $workerBuildDispatch
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'restore' -and $Arguments.Count -eq 2 -and $Arguments[1] -eq 'tests/domain/Domain.Tests.csproj'
        }
    }

    It 'retains the existing <Scope> preparation and release build' -ForEach @(
        @{ Scope = 'core' }, @{ Scope = 'full' }, @{ Scope = 'unit' }
    ) {
        $request.scope = $Scope
        $request.project = ''
        . $workerBuildDispatch
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'tool-restore' }
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'restore' -and $Arguments[1] -eq 'dirs.proj' }
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'build' -and $Arguments[1] -eq 'dirs.proj' }
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'release-build' -and $Arguments[1] -eq 'src/dirs.proj' }
    }

    It 'retains tool restore without a release build for nonfocused build-only requests' {
        $request.scope = 'core'; $request.project = ''; $request.buildOnly = $true
        . $workerBuildDispatch
        Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter { $Name -eq 'tool-restore' }
        Should -Invoke Invoke-WorkerCommand -Times 0 -Exactly -ParameterFilter { $Name -eq 'release-build' }
    }

    It 'discovers and runs only the selected focused project and filter' {
        $Phase = 'test'
        $OutputPath = Join-Path $TestDrive 'focused-worker'
        [IO.Directory]::CreateDirectory($OutputPath) | Out-Null
        $request = [pscustomobject]@{
            scope = 'focused'; project = 'tests/domain/Domain.Tests.csproj'; filter = 'FullyQualifiedName~Changed'
            runId = 'worker-test'; candidate = [pscustomobject]@{ fingerprint = 'candidate' }
        }
        $result = Get-EmptyUnifiedTestResult ([pscustomobject]@{
            version = 1; runId = 'worker-test'; candidate = $request.candidate; scope = 'focused'
            target = 'sandbox'; project = $request.project; filter = $request.filter; buildOnly = $false
        })
        $root = $TestDrive; $TimeoutSeconds = 30; $clock = [Diagnostics.Stopwatch]::StartNew()
        @{ runId = $request.runId; candidate = $request.candidate; build = @{ status = 'passed'; exitCode = 0 }; evidence = @() } |
            ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputPath 'worker-result.json')
        Mock Invoke-WorkerCommand {
            if ($Name -eq 'discovery') {
                Set-Content -LiteralPath (Join-Path $OutputPath 'discovery.log') -Value @('The following Tests are available:', '    Changed.Test')
            }
        }
        Mock Get-RunnerTestResult { [pscustomobject]@{ isComplete = $true; failureReason = $null } }
        Mock Get-CompletedTestAssemblies { @('Domain.Tests') }
        Mock Get-UnfinishedTestProjects { @() }
        Mock Get-TrxCaseSummary { [pscustomobject]@{ total = 1 } }
        Mock Assert-UnifiedTestResult {}

        . $workerBuildDispatch

        foreach ($expectedOperation in @('discovery', 'tests')) {
            Should -Invoke Invoke-WorkerCommand -Times 1 -Exactly -ParameterFilter {
                $Name -eq $expectedOperation -and $Arguments[1] -eq 'tests/domain/Domain.Tests.csproj' -and
                    $Arguments -contains '--filter' -and $Arguments -contains 'FullyQualifiedName~Changed'
            }
        }
        $result.completion.expectedCases | Should -Be 1
        $result.completion.completedCases | Should -Be 1
    }
}

Describe 'Test scope project selection' {
    BeforeEach {
        $script:scopeRoot = Join-Path $TestDrive 'scope-tests'
        foreach ($project in @(
            'agent/Agent.Tests/Agent.Tests.csproj',
            'domain/Domain.Tests/Domain.Tests.csproj',
            'extensions/Extension.Tests/Extension.Tests.csproj',
            'architecture/Architecture.Tests/Architecture.Tests.csproj',
            'gateway/Gateway.Tests/Gateway.Tests.csproj',
            'integration/Config.Tests/Config.Tests.csproj',
            'integration/BotNexus.Integration.E2E.Tests/BotNexus.Integration.E2E.Tests.csproj',
            'persistence/Persistence.Tests/Persistence.Tests.csproj',
            'scenarios/Scenarios.Tests/Scenarios.Tests.csproj',
            'other/Other.Tests/Other.Tests.csproj',
            'e2e/BotNexus.E2E.ServiceBus.Tests/BotNexus.E2E.ServiceBus.Tests.csproj',
            'e2e/BotNexus.E2E.PortalDesktop.Tests/BotNexus.E2E.PortalDesktop.Tests.csproj',
            'e2e/BotNexus.E2E.PortalMobile.Tests/BotNexus.E2E.PortalMobile.Tests.csproj'
        )) {
            $path = Join-Path $scopeRoot $project
            [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
            Set-Content -LiteralPath $path -Value '<Project><PackageReference Include="Microsoft.NET.Test.Sdk" /></Project>'
        }
        $support = Join-Path $scopeRoot 'gateway/Support/Support.csproj'
        [IO.Directory]::CreateDirectory((Split-Path -Parent $support)) | Out-Null
        Set-Content -LiteralPath $support -Value '<Project />'
    }

    It 'selects all test projects except integration, end-to-end, and browser projects' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope unit)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('Agent.Tests', 'Architecture.Tests', 'Domain.Tests', 'Extension.Tests', 'Gateway.Tests',
                'Other.Tests', 'Persistence.Tests', 'Scenarios.Tests')
    }

    It 'retains non-browser core categories while including unit and integration projects' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope core)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('Agent.Tests', 'Architecture.Tests', 'Config.Tests', 'Domain.Tests', 'Extension.Tests',
                'Gateway.Tests', 'Other.Tests', 'Persistence.Tests', 'Scenarios.Tests')
    }

    It 'adds non-browser end-to-end projects to core' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope e2e)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('Agent.Tests', 'Architecture.Tests', 'BotNexus.E2E.ServiceBus.Tests', 'Config.Tests',
                'Domain.Tests', 'Extension.Tests', 'Gateway.Tests', 'Other.Tests', 'Persistence.Tests', 'Scenarios.Tests')
    }

    It 'selects browser projects independently' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope browser)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('BotNexus.E2E.PortalDesktop.Tests', 'BotNexus.E2E.PortalMobile.Tests', 'BotNexus.Integration.E2E.Tests')
    }

    It 'selects every runnable project for full diagnostics' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope full)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('Agent.Tests', 'Architecture.Tests', 'BotNexus.E2E.PortalDesktop.Tests',
                'BotNexus.E2E.PortalMobile.Tests', 'BotNexus.E2E.ServiceBus.Tests', 'BotNexus.Integration.E2E.Tests', 'Config.Tests', 'Domain.Tests',
                'Extension.Tests', 'Gateway.Tests', 'Other.Tests', 'Persistence.Tests', 'Scenarios.Tests')
    }

    It 'selects only the SignalR browser project for the legacy playwright mode' {
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope playwright)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }) |
            Should -Be @('BotNexus.Integration.E2E.Tests')
    }

    It 'rejects E2E projects that cannot be attributed using the existing CORE filter convention' {
        $path = Join-Path $scopeRoot 'e2e/Unclassified.Tests/Unclassified.Tests.csproj'
        [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
        Set-Content -LiteralPath $path -Value '<Project><PackageReference Include="Microsoft.NET.Test.Sdk" /></Project>'
        { Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope core } | Should -Throw '*CORE*'
    }

    It 'uses the shared selector for dispatch and timeout attribution outside RunnerTimeout' {
        $root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
        $selector = Join-Path $root 'scripts/repo/test-library/TestScope.ps1'
        Test-Path -LiteralPath $selector -PathType Leaf | Should -BeTrue
        $timeoutSource = Get-Content -LiteralPath (Join-Path $root 'infra/buildtest/runner/RunnerTimeout.ps1') -Raw
        $timeoutSource | Should -Not -Match 'function\s+Get-TestScopeProjectPaths'
        foreach ($relative in @(
            'scripts/repo/test-library/Worker.ps1', 'scripts/repo/test-library/Invoke-BoundedCoreTests.ps1',
            'scripts/repo/test-library/CoreCapabilityMatrix.ps1', 'scripts/repo/test-adapters/remote-container/Adapter.ps1',
            'infra/buildtest/runner/entrypoint.ps1'
        )) {
            $source = Get-Content -LiteralPath (Join-Path $root $relative) -Raw
            $source | Should -Match 'Get-TestScopeProjectPaths'
            $source | Should -Not -Match 'Get-ExpectedTestProjects|Get-ExpectedProjectsForMode'
        }
    }

    It 'ignores output directories and explicitly disabled test projects' {
        foreach ($project in @('gateway/obj/Generated.Tests.csproj', 'gateway/bin/Generated.Tests.csproj')) {
            $path = Join-Path $scopeRoot $project
            [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
            Set-Content -LiteralPath $path -Value '<Project><PackageReference Include="Microsoft.NET.Test.Sdk" /></Project>'
        }
        Set-Content -LiteralPath (Join-Path $scopeRoot 'gateway/Support/Support.csproj') `
            -Value '<Project><IsTestProject>false</IsTestProject><PackageReference Include="Microsoft.NET.Test.Sdk" /></Project>'
        $projects = @(Get-TestScopeProjectPaths -TestsRoot $scopeRoot -Scope unit)
        @($projects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) } | Sort-Object) |
            Should -Be @('Agent.Tests', 'Architecture.Tests', 'Domain.Tests', 'Extension.Tests', 'Gateway.Tests',
                'Other.Tests', 'Persistence.Tests', 'Scenarios.Tests')
    }

    It 'returns no projects for a missing test root' {
        @(Get-TestScopeProjectPaths -TestsRoot (Join-Path $scopeRoot 'missing') -Scope unit).Count | Should -Be 0
    }

    It 'accepts the <Scope> selection for an isolated adapter' -ForEach @(
        @{ Scope = 'unit' }
        @{ Scope = 'core' }
        @{ Scope = 'e2e' }
        @{ Scope = 'browser' }
    ) {
        { Assert-TestRequest -Scope $Scope -Target local-container -Project '' -Filter '' } | Should -Not -Throw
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

    It 'rejects standalone timeout results without the underlying fixture log' {
        $adapterRequest.buildOnly = $false
        $adapterRequest.scope = 'focused'
        $adapterRequest.project = 'infra/buildtest/runner/tests/RunnerTimeout.Tests.ps1'
        $adapterResult = Get-EmptyUnifiedTestResult $adapterRequest
        Mock Assert-LocalTestSafety {}
        Mock Invoke-BoundedProcess {
            Set-Content -LiteralPath (Join-Path $adapterOutput 'focused.xml') -Value '<test-results total="1"><test-case result="Success"/></test-results>'
            [pscustomobject]@{ version = 1; runId = $adapterRequest.runId; candidateFingerprint = $adapterRequest.candidate.fingerprint; expectedCases = 1 } |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $adapterOutput 'focused-discovery.json')
            [pscustomobject]@{ ExitCode = 0; TimedOut = $false }
        }
        { Invoke-LocalTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput -TimeoutSeconds 30 } |
            Should -Throw '*fixture evidence*'
    }

    It 'blocks Windows Sandbox without claiming container equivalence' {
        { Invoke-WindowsSandboxTestAdapter -Result $adapterResult -Options @{} } | Should -Throw '*Windows Sandbox*'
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
            -TimeoutSeconds 30 -Options @{ ContainerEngine = 'podman'; ContainerConnection = ''; ContainerImage = 'test-image' } } | Should -Throw '*explicit*'
    }

    It 'blocks a configured container before any engine command without actual mount provenance' {
        Mock Invoke-TestEngine { throw 'Engine must not be invoked.' }
        Mock Get-SourceSnapshotManifest { throw 'Source capture must not start.' }
        { Invoke-LocalContainerTestAdapter -Request $adapterRequest -Result $adapterResult -Root $TestDrive -OutputPath $adapterOutput `
            -TimeoutSeconds 30 -Options @{ ContainerEngine = 'docker'; ContainerConnection = 'dedicated'; ContainerImage = 'image' } } |
            Should -Throw '*mount*'
        Should -Invoke Invoke-TestEngine -Times 0
    }

    It 'rejects local-container capability evidence when actual mounts are unverified' {
        $adapterRequest | Add-Member -NotePropertyName coreLane -NotePropertyValue 'linux'
        $adapterRequest | Add-Member -NotePropertyName execution -NotePropertyValue ([pscustomobject]@{ operatingSystem = 'linux' })
        { Get-LocalContainerExecutionId -Request $adapterRequest -Files @{} -Root $TestDrive -Tests $null } |
            Should -Throw '*mount*'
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
        Mock Get-TestScopeProjectPaths { @('One.Tests.csproj') }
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
        @{ Path = 'scripts/repo/test-library/Policy.ps1' }
        @{ Path = 'scripts/repo/test-adapters/local/Safety.psd1' }
        @{ Path = 'global.json' }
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

    It 'allows only the reviewed standalone timeout fixture through local focused policy' {
        { Assert-TestRequest -Scope focused -Target local -Project 'infra/buildtest/runner/tests/RunnerTimeout.Tests.ps1' -Filter '' } |
            Should -Not -Throw
        { Assert-TestRequest -Scope focused -Target local -Project 'infra/buildtest/runner/tests/RunnerTimeout.Tests.ps1' -Filter 'anything' } |
            Should -Throw '*filter*'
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


. (Join-Path $PSScriptRoot 'test-library/TargetSelection.Tests.ps1')
. (Join-Path $PSScriptRoot 'test-library/ResultAcceptance.Tests.ps1')
. (Join-Path $PSScriptRoot 'test-library/FacadeDispatch.Tests.ps1')
