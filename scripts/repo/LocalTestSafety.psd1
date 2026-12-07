@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/TestingPolicy.ps1'
            Sha256 = 'B7478AD9306071D19AAB1B1B34A9D4F4742ED22C9CB027799CD33BD74E6276A3'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = '489F811BED31866B4CE9B748AD6E5E5C08D52D2AAC6659E62D5AAB0EDC31D1FC'
        }
        @{
            Path = 'scripts/repo/test-adapters/Local.ps1'
            Sha256 = '78429B8EE5942C3723DD9C3A73247BCBA61DCB0FAFEDDCE5CC9D566154A9AE9B'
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
            Sha256 = '496FB47D255C48A812825CA98C83766ABFD2DC24260A9DB7EA2CE858C46DBCBC'
        }
        @{
            Path = 'scripts/repo/SourceSnapshot.psm1'
            Sha256 = 'D90133A027CDF786BC5081D6A718F8B00C842172CF7AA2A59FF303F630DC2E5C'
        }
    )
}
