@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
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
            Sha256 = 'E0AE38CB330D0915C24B2E19C998C2099090526CA26B5F73F0187151C9357CE0'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = '8D038B7BF7F0A8B3A292AA1F35968F14C5FC416988B11A0DBEBB47F36399745A'
        }
        @{
            Path = 'scripts/repo/test-adapters/local/Adapter.ps1'
            Sha256 = 'C8820920A358C10F8AD71DD238DB8D13B3E68E19E63DFA1C5E9E45A7304F29DC'
        }
        @{
            Path = 'scripts/repo/test-adapters/local-container/Adapter.ps1'
            Sha256 = '6E2519411F347E2811B8CC4B3DDADE66D3DF70EB205B7E7BD064344490827F40'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/Adapter.ps1'
            Sha256 = '86DF25A0B735D5DE52A2A618156E2ED9021A859EB6F6C892574D404EF9735709'
        }
        @{
            Path = 'scripts/repo/test-adapters/sandbox/Adapter.ps1'
            Sha256 = '56FD70D77D669767A3C509E6461BC15E75262846AF3E85AF1BA03D39F92BC419'
        }
        @{
            Path = 'scripts/repo/test-library/SourceSnapshot.psm1'
            Sha256 = 'D90133A027CDF786BC5081D6A718F8B00C842172CF7AA2A59FF303F630DC2E5C'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerTimeout.ps1'
            Sha256 = '9632458CB91BA670B8F038EA7EA5A20D8741CFC6E46C11D5128979892A3DFB93'
        }
        @{
            Path = 'scripts/repo/Invoke-PreCommitValidation.ps1'
            Sha256 = '746D3CD7DF479FC69D86C8F8473BA3F908B124AEC60EF73D9465904013D4AA06'
        }
        @{
            Path = 'scripts/repo/Get-ValidationMode.ps1'
            Sha256 = '89D98343EBEAAE2041A8174582A87E959C8692586069D25146454BB4B0590F23'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1'
            Sha256 = 'C1C9DE69FAC1B9FEB6D24C4B88DB960C86EC4A5ABFFEB610CA34853C321F3848'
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
