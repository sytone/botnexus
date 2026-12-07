@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/TestingPolicy.ps1'
            Sha256 = 'C01EEEE821DC365C1EAA74800FEBA18FE9F95D176F5E84F1B17B4629FD0B81B4'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = '8A8757BA578D4E3980C0637850329FCD6849EF66A6F7B4E6E610FC49577B37EA'
        }
        @{
            Path = 'scripts/repo/test-adapters/Local.ps1'
            Sha256 = 'D908A756BD584F2BB5DA181BEE3C2E90C5CD6CD69A267161BFED10C1F3E07502'
        }
        @{
            Path = 'scripts/repo/test-adapters/LocalContainer.ps1'
            Sha256 = '35B0D4D1D160E28E7131C466A048F9FC4FF27AA92CA4919F93CF0E153A293CE7'
        }
        @{
            Path = 'scripts/repo/test-adapters/AzureContainer.ps1'
            Sha256 = '9932128B365398D4246E3FC060936868F972F22D098A976B2777BDA9F329A301'
        }
        @{
            Path = 'scripts/repo/test-adapters/WindowsSandbox.ps1'
            Sha256 = '7DDAED42E63502A1A9C50E027EB85B17F96E5D7F33AD27C36D70A7EC0148233C'
        }
        @{
            Path = 'scripts/repo/SourceSnapshot.psm1'
            Sha256 = 'D90133A027CDF786BC5081D6A718F8B00C842172CF7AA2A59FF303F630DC2E5C'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerTimeout.ps1'
            Sha256 = '9632458CB91BA670B8F038EA7EA5A20D8741CFC6E46C11D5128979892A3DFB93'
        }
        @{
            Path = 'scripts/repo/Invoke-PreCommitValidation.ps1'
            Sha256 = '3805745C0828F18E81320AE3B4CF3374D264E1ACDD8D2F5A644EBCCCB4D360AF'
        }
        @{
            Path = 'scripts/repo/Get-ValidationMode.ps1'
            Sha256 = '89D98343EBEAAE2041A8174582A87E959C8692586069D25146454BB4B0590F23'
        }
        @{
            Path = 'scripts/repo/RunnerReleaseCompatibility.psm1'
            Sha256 = '3D8BE473A4A0C326604C4F4A34E0657ED05C6FA4596F933AC695C4B02D4FD894'
        }
        @{
            Path = 'infra/buildtest/runner/RunnerResult.ps1'
            Sha256 = '99386346F9E8256E6CF582C2D3E208EEA303C57A074A9505227D3A4918A792E2'
        }
        @{
            Path = 'scripts/repo/CoreCapabilityMatrix.ps1'
            Sha256 = '8B6B54FD848BD138E2E450147380BCB1EAB24FCF05EF39DE0709A8263502378B'
        }
    )
}
