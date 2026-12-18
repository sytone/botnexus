Describe 'Qualified adapter receipt acceptance' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Adapter.ps1')
    }

    BeforeEach {
        $candidate = [pscustomobject]@{
            fingerprint = 'candidate'; head = 'head'; baseRef = 'base'; baseCommit = 'commit'; tree = 'tree'
            sourceSnapshot = [pscustomobject]@{ digest = 'source' }
        }
        $receipt = [pscustomobject]@{
            version = 2; runId = 'run'; mode = 'core'
            fingerprint = 'candidate'; head = 'head'; baseRef = 'base'; baseCommit = 'commit'; tree = 'tree'
            sourceSnapshot = [pscustomobject]@{ version = 1; verified = $true; digest = 'source'; runId = 'run' }
        }
    }

    It 'rejects stale receipt <Field> before consulting operator qualification' -ForEach @(
        @{ Field = 'fingerprint' }, @{ Field = 'head' }, @{ Field = 'baseRef' },
        @{ Field = 'baseCommit' }, @{ Field = 'tree' }, @{ Field = 'runId' }, @{ Field = 'mode' }
    ) {
        $receipt.$Field = 'wrong'
        { Assert-TestAdapterReceipt -Receipt $receipt -Candidate $candidate -RunId run -Mode core -Root $TestDrive } |
            Should -Throw '*Azure receipt*'
    }

    It 'rejects an obsolete receipt schema' {
        $receipt.version = 1
        { Assert-TestAdapterReceipt -Receipt $receipt -Candidate $candidate -RunId run -Mode core -Root $TestDrive } |
            Should -Throw '*Azure receipt*'
    }

    It 'rejects invalid receipt source proof <Field>' -ForEach @(
        @{ Field = 'version'; Value = 0 }, @{ Field = 'verified'; Value = $false },
        @{ Field = 'verified'; Value = 'true' }, @{ Field = 'digest'; Value = 'wrong' },
        @{ Field = 'runId'; Value = 'wrong' }
    ) {
        $receipt.sourceSnapshot.$Field = $Value
        { Assert-TestAdapterReceipt -Receipt $receipt -Candidate $candidate -RunId run -Mode core -Root $TestDrive } |
            Should -Throw '*Azure receipt*'
    }
}
