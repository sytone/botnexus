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
            Sha256 = 'C784DCA6F2B0AA7774233614CFD733D06DE7AA0282B0F452B69EFB7F0702C50C'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = 'C676B07B756A7AF153FD8798DB3ED1822DCF53FA65764F3A844520574E5A01F7'
        }
        @{
            Path = 'scripts/repo/test-adapters/local/Adapter.ps1'
            Sha256 = '399983F38C49D0AD5CECDA5A63CCE684947C6366A79AE315D5DABD9A03608AD5'
        }
        @{
            Path = 'scripts/repo/test-adapters/local-container/Adapter.ps1'
            Sha256 = '62524E09BAD9644830D3EB097BCED69BC6FEC17A07145648893B5F8343A0B80C'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/Adapter.ps1'
            Sha256 = 'EEE50BC318E7AC6737489A6B955D1D5B77179DCB915AAB9C47336D6FFD6657D1'
        }
        @{
            Path = 'scripts/repo/test-adapters/sandbox/Adapter.ps1'
            Sha256 = '4B59D1FC1F2EEFBE0F434A164D3DD7FFBF395195EDE4ECC3E12727F4530214AF'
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
            Sha256 = 'D44C7F8101840B1A2B6143CFE509AF6C939B837D55C61FB5581862678649D1F3'
        }
        @{
            Path = 'scripts/repo/Get-ValidationMode.ps1'
            Sha256 = '89D98343EBEAAE2041A8174582A87E959C8692586069D25146454BB4B0590F23'
        }
        @{
            Path = 'scripts/repo/test-adapters/remote-container/RunnerReleaseCompatibility.psm1'
            Sha256 = 'A9C5E37714C8B11B0969D4FF3675DDA5FF3A69AFFA696BDAF339BF93ABAD50DC'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerResult.ps1'
            Sha256 = '99386346F9E8256E6CF582C2D3E208EEA303C57A074A9505227D3A4918A792E2'
        }
        @{
            Path = 'scripts/repo/test-library/CoreCapabilityMatrix.ps1'
            Sha256 = 'E99E7AB14D4E1A563A6EA020BB7DA35AF3831F1C4CA8373ACB91CBB1FF6DB849'
        }
    )
}
