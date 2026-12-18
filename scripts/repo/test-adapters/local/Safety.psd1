@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/test-library/FacadeDispatch.Tests.ps1'
            Sha256 = '387AEB95D9388D79946868EB6FA300024016F60400D4E61B303DDC9F43F86B67'
        }
        @{
            Path = 'scripts/repo/test.ps1'
            Sha256 = 'ED666102799D02E8E70823F5478CBF755C2653921D8E8C54643893C803123513'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/Receipt.Tests.ps1'
            Sha256 = 'B6958BA7978E239893CFBAB5E8F4DF915D2DA22BC69FE0134A7C095B6B9E3AED'
        }
        @{
            Path = 'scripts/repo/test-library/Testing.psm1'
            Sha256 = '0BA0AFF1BE69E4D64A94F499B5C09B35858A9E20FD335BABA7700CA8DED0EC69'
        }
        @{
            Path = 'scripts/repo/test-library/CoreTestFailureDiagnostics.ps1'
            Sha256 = '9089F9F6013C530705D5202D5DAB8D044FD9D0D614CF14D2F12085CB9C9FEB41'
        }
        @{
            Path = 'scripts/repo/test-library/Policy.ps1'
            Sha256 = 'C360EB4DBE30F5BC6F7C160B18A60F5073F8E1EA35356B4C78CF63DAB4C0B2FA'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = 'C5FCC6A99FBB2C269DD1C81A2260E3A42EADB77B4BB54335046136AF803E1080'
        }
        @{
            Path = 'scripts/repo/ValidationSteps.psm1'
            Sha256 = '445F7B0B90620FAC972578569D5CBACE09358F508BCF72F3D728DE384B13CFF8'
        }
        @{
            Path = 'scripts/repo/test-adapters/local/Adapter.ps1'
            Sha256 = '8B5F37437BD6006CD1DB8BA74ADC786464FB976F1A418D0E940F18CBE157A608'
        }
        @{
            Path = 'scripts/repo/test-adapters/local-container/Adapter.ps1'
            Sha256 = '6E2519411F347E2811B8CC4B3DDADE66D3DF70EB205B7E7BD064344490827F40'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/Adapter.ps1'
            Sha256 = '7294901C9ADBB2D5E833FFD77270D324999D4F608A55A0A8C70E7AA9E33B24C1'
        }
        @{
            Path = 'scripts/repo/test-adapters/sandbox/Adapter.ps1'
            Sha256 = '56FD70D77D669767A3C509E6461BC15E75262846AF3E85AF1BA03D39F92BC419'
        }
        @{
            Path = 'scripts/repo/test-library/SourceSnapshot.psm1'
            Sha256 = '35902E57F9DE88927C026DD7BA90E6E4E96CC6E4A93298FB1BB11A601B57AAAF'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerTimeout.ps1'
            Sha256 = 'A98B681B06E6CE946176188CCC964415D726D1FB69C4573A6F407A7E17633ABA'
        }
        @{
            Path = 'scripts/repo/test-library/TargetSelection.Tests.ps1'
            Sha256 = '99C068A06EE4EB508B654892EF2E1D67B92B5509F43570BC7FE6C03D1E4E5B3A'
        }
        @{
            Path = 'scripts/repo/test-library/ResultAcceptance.Tests.ps1'
            Sha256 = '55A17D81E975E75C213BA546FB8A066E1B7877882B8653F14B254568DE3C6A5E'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1'
            Sha256 = 'F2F7157FC524E30DA6D58B479E260F44FD51EDBDD688520F5C4D721C196B836C'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerResult.ps1'
            Sha256 = '99386346F9E8256E6CF582C2D3E208EEA303C57A074A9505227D3A4918A792E2'
        }
        @{
            Path = 'scripts/repo/test-library/CoreCapabilityMatrix.ps1'
            Sha256 = '1B16BB8FEA3E157596A9DF1072D1D923E6689F28E3C96519CBBE30274CE2107C'
        }
    )
}
