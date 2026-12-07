@{
    Version = 1
    # Source-reviewed closure: synthetic fixtures; process calls are mocked or rejected.
    Files = @(
        @{
            Path = 'scripts/repo/TestingPolicy.ps1'
            Sha256 = 'AB09762C707D7513529ADA4D23EEE1384D3EE13B444BD279DE5F6E05C88A5C7E'
        }
        @{
            Path = 'scripts/repo/UnifiedTesting.Tests.ps1'
            Sha256 = 'E8301F052C74B39793F68AA5E73663C415523F974E73E0706C7076D945B9C0C8'
        }
        @{
            Path = 'scripts/repo/test-adapters/Local.ps1'
            Sha256 = '33F96A24F53FB74A7EF6BA6FAC48658D3EC46FE1C58B9AF5E75397E97C3A71DC'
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
    )
}
