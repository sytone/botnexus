Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-BotNexusTestArguments {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('focused', 'impacted', 'unit', 'integration', 'architecture', 'e2e', 'browser', 'core')][string]$Scope,
        [string]$Project,
        [string]$ProjectsFile,
        [string]$Filter,
        [Parameter(Mandatory)][string]$ResultsDirectory,
        [string]$Configuration = 'Debug',
        [switch]$NoBuild,
        # Returns the matching build command instead. Building the selection before testing it, as
        # CI does, avoids a static-web-assets race when one dotnet test builds the Blazor projects.
        [switch]$Build
    )

    if ($Scope -eq 'focused' -and -not $Project -and -not $Filter) {
        throw 'Focused scope requires -Project or -Filter.'
    }
    if ($Scope -ne 'focused' -and $Project) {
        throw '-Project can only be used with focused scope.'
    }
    if ($Scope -eq 'impacted' -and -not $ProjectsFile) {
        throw 'Impacted scope requires a resolved project list.'
    }

    $target = if ($Project) { $Project } else { 'tests/dirs.proj' }
    $arguments = @(if ($Build) { 'build' } else { 'test' }) + @($target, '--nologo', '--tl:off', '-c', $Configuration)
    if ($Scope -ne 'focused') { $arguments += "-p:BotNexusTestScope=$Scope" }
    if ($Scope -eq 'impacted') { $arguments += "-p:BotNexusTestProjectsFile=$ProjectsFile" }
    if ($Build) { return $arguments }
    $arguments += @('--logger', 'trx;LogFilePrefix=tests', '--results-directory', $ResultsDirectory)
    if ($Filter) { $arguments += @('--filter', $Filter) }
    if ($NoBuild) { $arguments += '--no-build' }
    return $arguments
}

function Get-BotNexusDefaultTestEnvironment {
    <#
    .SYNOPSIS
    Chooses the environment Invoke-Tests uses when -Environment is omitted.
    .DESCRIPTION
    Only pester, ci-core, and focused runs of a tests/unit project run on the host by default.
    Everything else defaults to local-container so test hosts and gateways stay isolated.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][string]$Scope,
        [string]$Project
    )

    if ($Scope -in @('pester', 'ci-core')) { return 'local' }
    if ($Scope -eq 'focused' -and $Project -and ($Project -replace '\\', '/') -match '^(\./)?tests/unit/') { return 'local' }
    return 'local-container'
}

function New-BotNexusSourceSnapshot {
    <#
    .SYNOPSIS
    Archives the worktree for an isolated environment that builds its own copy.
    .DESCRIPTION
    Captures what the developer would commit (tracked plus untracked, non-ignored files, minus
    tracked files deleted in the working tree) into OutputPath/source.tar, so a container or
    Sandbox never writes bin/obj into the host checkout. Also returns the git common directory
    and the worktree's git directory relative to it, which the guest mounts read-only and
    points its .git file at.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$WorktreePath,
        [Parameter(Mandatory)][string]$OutputPath
    )

    $git = Get-Command -Name git -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $gitPaths = @(& $git -C $WorktreePath rev-parse --path-format=absolute --git-dir --git-common-dir)
    if ($LASTEXITCODE -ne 0 -or $gitPaths.Count -ne 2) { throw "'$WorktreePath' is not a git worktree." }
    $commonDir = [IO.Path]::GetFullPath($gitPaths[1])
    $relativeGitDir = [IO.Path]::GetRelativePath($commonDir, [IO.Path]::GetFullPath($gitPaths[0])).Replace('\', '/')

    $deleted = @((& $git -C $WorktreePath ls-files --deleted -z) -split "`0" | Where-Object { $_ })
    $files = @((& $git -C $WorktreePath ls-files --cached --others --exclude-standard --deduplicate -z) -split "`0" |
        Where-Object { $_ -and $deleted -notcontains $_ })
    if ($LASTEXITCODE -ne 0 -or $files.Count -eq 0) { throw "Unable to list the files in '$WorktreePath'." }
    $fileList = Join-Path $OutputPath 'source-files.txt'
    $archive = Join-Path $OutputPath 'source.tar'
    [IO.File]::WriteAllLines($fileList, [string[]]$files)
    try {
        & tar -cf $archive -C $WorktreePath -T $fileList
        if ($LASTEXITCODE -ne 0) { throw 'Unable to snapshot the worktree.' }
    }
    finally { Remove-Item -LiteralPath $fileList -Force -ErrorAction SilentlyContinue }
    [pscustomobject]@{ Archive = $archive; GitCommonDir = $commonDir; RelativeGitDir = $relativeGitDir }
}

function New-BotNexusMinimalTrx {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TrxPath,
        [Parameter(Mandatory)][string]$TestName,
        [Parameter(Mandatory)][int]$ExitCode
    )

    $outcome = if ($ExitCode -eq 0) { 'Passed' } else { 'Failed' }
    $counterPassed = if ($ExitCode -eq 0) { '1' } else { '0' }
    $counterFailed = if ($ExitCode -eq 0) { '0' } else { '1' }
    $escapedName = [Security.SecurityElement]::Escape($TestName)
    $escapedPath = [Security.SecurityElement]::Escape([IO.Path]::GetFileName($TrxPath))
    $trx = @"
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <ResultSummary outcome="$outcome">
    <Counters total="1" executed="1" passed="$counterPassed" failed="$counterFailed" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
  </ResultSummary>
  <Results>
    <UnitTestResult testName="$escapedName" outcome="$outcome">
      <Output><StdOut>$escapedPath</StdOut></Output>
    </UnitTestResult>
  </Results>
</TestRun>
"@
    Set-Content -LiteralPath $TrxPath -Value $trx -Encoding utf8NoBOM
    return $TrxPath
}

Export-ModuleMember -Function Get-BotNexusTestArguments, Get-BotNexusDefaultTestEnvironment, New-BotNexusSourceSnapshot, New-BotNexusMinimalTrx
