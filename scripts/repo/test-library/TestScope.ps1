Set-StrictMode -Version Latest

function Get-TestScopeProjectPaths {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $TestsRoot,
        [Parameter(Mandatory)][ValidateSet('unit', 'core', 'e2e', 'browser', 'full', 'playwright')][string] $Scope
    )

    if (-not (Test-Path -LiteralPath $TestsRoot -PathType Container)) { return @() }
    $root = [IO.Path]::GetFullPath($TestsRoot)
    $browserProjects = @(
        'BotNexus.Integration.E2E.Tests',
        'BotNexus.E2E.PortalDesktop.Tests',
        'BotNexus.E2E.PortalMobile.Tests'
    )
    return @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.csproj' |
        Where-Object { $_.FullName.Replace('\', '/') -notmatch '/(bin|obj)/' } |
        Where-Object {
            $text = Get-Content -LiteralPath $_.FullName -Raw
            $text -and ($text -match 'Microsoft\.NET\.Test\.Sdk') -and ($text -notmatch '<IsTestProject>\s*false')
        } |
        Where-Object {
            $relative = [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/')
            $isBrowser = $_.BaseName -in $browserProjects
            $isIntegration = $relative.StartsWith('integration/', [StringComparison]::OrdinalIgnoreCase)
            $isE2E = $relative.StartsWith('e2e/', [StringComparison]::OrdinalIgnoreCase)
            $name = $_.BaseName
            $isCoreExcludedName = $name -like '*BotNexus.Integration.E2E*' -or $name -like '*BotNexus.E2E*'
            if ($Scope -eq 'core' -and $isE2E -and -not $isCoreExcludedName) {
                throw "E2E project does not match the existing CORE filter convention: $relative"
            }
            switch ($Scope) {
                'unit' { -not ($isIntegration -or $isE2E -or $isBrowser) }
                'core' { -not ($isE2E -or $isBrowser -or $isCoreExcludedName) }
                'e2e' { -not $isBrowser }
                'browser' { $isBrowser }
                'full' { $true }
                'playwright' { $name -eq 'BotNexus.Integration.E2E.Tests' }
            }
        } |
        ForEach-Object { $_.FullName } |
        Sort-Object)
}
