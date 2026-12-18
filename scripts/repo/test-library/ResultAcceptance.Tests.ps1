Describe 'Unified result acceptance' {
    BeforeAll {
        Import-Module (Join-Path $PSScriptRoot 'Testing.psm1') -DisableNameChecking
    }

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

    It 'rejects a stale candidate head even when the fingerprint matches' {
        $result.candidate = [pscustomobject]@{ head = 'old-head'; fingerprint = 'candidate-one'; sourceSnapshot = [pscustomobject]@{ digest = 'source-one' } }
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*candidate*'
    }

    It 'rejects a stale source snapshot even when the candidate identity matches' {
        $result.candidate = [pscustomobject]@{ head = 'head-one'; fingerprint = 'candidate-one'; sourceSnapshot = [pscustomobject]@{ digest = 'old-source' } }
        { Assert-UnifiedTestResult -Request $request -Result $result } | Should -Throw '*source*'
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
