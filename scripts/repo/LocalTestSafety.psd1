@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/TestingPolicy.ps1'
            Sha256 = '053A68916A1C0C3BD6781110F92614B4815B22EC93038C205482A85FF474890B'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = 'D06BC15E7F8DF624C36DD61F766925215B178A97FE6334EE5C857DF7A53FC35D'
        }
        @{
            Path = 'scripts/repo/test-adapters/Local.ps1'
            Sha256 = 'D908A756BD584F2BB5DA181BEE3C2E90C5CD6CD69A267161BFED10C1F3E07502'
        }
        @{
            Path = 'scripts/repo/test-adapters/LocalContainer.ps1'
            Sha256 = 'AB3666FDE1A4644B286CAF81F19DF0748580372486592C20173415DC53715D93'
        }
        @{
            Path = 'scripts/repo/test-adapters/AzureContainer.ps1'
            Sha256 = '2D49B6CAB54B47B63A6B0EAD6415D50DA90C3D63DD7631493214AA17A0E9B0B7'
        }
        @{
            Path = 'scripts/repo/test-adapters/WindowsSandbox.ps1'
            Sha256 = '1886BCA1CAF32089046B5BF5B123AA4200AB91104D74C68C231E922BBFB6F7CA'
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
            Sha256 = '62E66B8A06984D0AD4EF095DB3B5348CAA7306F980C5CC517430772802FE4338'
        }
        @{
            Path = 'scripts/repo/Get-ValidationMode.ps1'
            Sha256 = '89D98343EBEAAE2041A8174582A87E959C8692586069D25146454BB4B0590F23'
        }
        @{
            Path = 'scripts/repo/RunnerReleaseCompatibility.psm1'
            Sha256 = '3D8BE473A4A0C326604C4F4A34E0657ED05C6FA4596F933AC695C4B02D4FD894'
        }
    )
}
