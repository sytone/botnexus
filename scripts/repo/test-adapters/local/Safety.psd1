@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures and bounded PowerShell-only timeout probes.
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
            Sha256 = '3781812DAD1A930B4248D18171A240EE7E5D1B50A3AB8CAB22025A24C7533482'
        }
        @{
            Path = 'scripts/repo/test-library/TestScope.ps1'
            Sha256 = 'BA65DC9BBF6A50451EF9F62B9386B0EC1366C5C5C89D206534B24251E16B083C'
        }
        @{
            Path = 'scripts/repo/test-library/CoreTestFailureDiagnostics.ps1'
            Sha256 = '9089F9F6013C530705D5202D5DAB8D044FD9D0D614CF14D2F12085CB9C9FEB41'
        }
        @{
            Path = 'scripts/repo/test-library/Worker.ps1'
            Sha256 = '27F96972B7DEC94DBAB0D708C88EC8FADB9C91790E84CB5731B4814B3732B77D'
        }
        @{
            Path = 'scripts/repo/test-library/Policy.ps1'
            Sha256 = '4900B8A9964D892932A3D5E33C8DF3DBF55B92FFC26BB1B2423EF286CCBE6F4B'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = '7A235932ABFE28E22449651DD489A77D850719F0484059D28BAC072E4150CF99'
        }
        @{
            Path = 'scripts/repo/test-library/RunnerTimeout.Local.Tests.ps1'
            Sha256 = '4739583A4E0B285107124484F45408466359FE3A03E26691FEC37FE23C314CF5'
        }
        @{
            Path = 'infra/buildtest/runner/tests/RunnerTimeout.Tests.ps1'
            Sha256 = '0853B6F6A8DB9D3A9CEEAF1DE9B2F5C994C09B43585BC02AE023CA2905603E49'
        }
        @{
            Path = 'scripts/repo/test-adapters/local/Adapter.ps1'
            Sha256 = '7EC715B23B3D28241F3D3B531AF06064F097E7AD77FCE90A89225A85A23DA55F'
        }
        @{
            Path = 'scripts/repo/test-adapters/local-container/Adapter.ps1'
            Sha256 = 'E93EA77F9A477BB4CE0E7E5C9C4491EAA6F77A5612E9A120FFBD19B10E47D407'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/Adapter.ps1'
            Sha256 = '80E7E5DA825B059BDA2AF1556F8977A66BE21CF0A95DEBD679E001A19FE77DDF'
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
            Sha256 = '9327B8FA7E199E73D16B35926DB8B6FB335C7AFEE0BDE7748F1C3387AB6ED0D6'
        }
        @{
            Path = 'scripts/repo/test-library/TargetSelection.Tests.ps1'
            Sha256 = '488E05E8FB6C12B180934F34584B7CBCC74D5F0AE82B3BCB0254465A66EC1F85'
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
            Sha256 = '122E79C0AD3CEA613A7574AAE62C67882ED0590F1DF645C5A5AF49F85AEAC176'
        }
    )
}
