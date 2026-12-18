Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Import-Module (Join-Path $PSScriptRoot '../../ValidationFreshness.psm1')

function Get-BotNexusImpactedTestProjects {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$WorktreePath,
        [string]$From = 'origin/main'
    )

    $PSNativeCommandUseErrorActionPreference = $false
    $testsRoot = Join-Path $WorktreePath 'tests'
    $scratch = [IO.Directory]::CreateTempSubdirectory('botnexus-affected-').FullName
    Push-Location -LiteralPath $WorktreePath
    try {
        $base = Resolve-BotNexusValidationBaseRef -RepoRoot $WorktreePath -BaseRef $From
        if ($null -ne $base.FetchError) {
            Write-Warning "Could not refresh '$From'; using the cached ref. $($base.FetchError)"
        }
        Write-Host "Analyzing affected projects since $From (comparison commit: $($base.MergeBase))."

        $restoreOutput = & dotnet tool restore --verbosity quiet 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Could not restore the affected-project analyzer: $($restoreOutput -join "`n")"
        }

        $affected = @(foreach ($comparison in @('branch', 'working')) {
            $arguments = @('affected', '-f', 'text', '--output-dir', $scratch, '--output-name', $comparison)
            if ($comparison -eq 'branch') { $arguments += @('--from', $base.MergeBase) }
            $output = & dotnet @arguments 2>&1
            if ($LASTEXITCODE -eq 166) { continue } # dotnet-affected: no affected projects
            if ($LASTEXITCODE -ne 0) {
                throw "Affected-project analysis failed for $comparison changes (exit $LASTEXITCODE): $($output -join "`n")"
            }
            Get-Content -LiteralPath (Join-Path $scratch "$comparison.txt") | Where-Object { $_ }
        })

        $projects = @(
            foreach ($path in $affected) {
                $absolute = [IO.Path]::GetFullPath($path, $WorktreePath)
                $relative = [IO.Path]::GetRelativePath($testsRoot, $absolute).Replace('\', '/')
                if ($relative -like '../*' -or [IO.Path]::IsPathRooted($relative) -or
                    $relative -notlike '*Tests.csproj' -or $relative -match '(^|/)(bin|obj)/') { continue }
                if (-not (Test-Path -LiteralPath $absolute -PathType Leaf)) {
                    throw "Affected test project does not exist: $absolute"
                }
                $relative
            }
            Get-ChildItem -LiteralPath $testsRoot -Filter '*.Tests.csproj' -Recurse -File |
                Where-Object {
                    $_.Name -match '\.(Architecture|Scenarios)\.Tests\.csproj$' -and
                    $_.FullName -notmatch '[\\/](bin|obj)[\\/]'
                } |
                ForEach-Object { [IO.Path]::GetRelativePath($testsRoot, $_.FullName).Replace('\', '/') }
        )
        if ($projects.Count -eq 0) { throw 'No impacted or safety-net test projects were found.' }
        $projects | Sort-Object -Unique -CaseSensitive
    }
    finally {
        Pop-Location
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}

Export-ModuleMember -Function Get-BotNexusImpactedTestProjects
