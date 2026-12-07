@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/TestingPolicy.ps1'
            Sha256 = '1186EF47A4BA71C71880BAD7E09FD5A6E95A23AFB4954ACEE177237B20E97CA8'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = '2EB5C330AC0303734AF1B66B7FABB8358342F8B19DEB07EE535076B2B0E9C4E1'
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
            Sha256 = '751C6A26E066B7FD38C2847889492D774CE7B961E55D1E24076BA036F3E5BB96'
        }
    )
}
