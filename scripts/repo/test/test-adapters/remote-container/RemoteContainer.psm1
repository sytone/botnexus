Set-StrictMode -Version Latest

Import-Module (Join-Path $PSScriptRoot 'SourceSnapshot.psm1') -Force

function New-RemoteSourcePayload {
    <#
    .SYNOPSIS
        Captures the exact worktree state into the payload the remote runner image restores.

    .DESCRIPTION
        The runner image verifies source against a manifest rather than trusting a pushed ref, so
        committed, staged, unstaged and untracked (non-ignored) files all travel without a push.
        The payload is a gzip tar of repository.bundle, workspace.zip, source-manifest.json and
        SourceSnapshot.psm1 - the module ships inside the payload because the runner uses it to
        restore and verify the tree. Throws when the source changes while it is being captured.

    .PARAMETER RepoRoot
        Git worktree to capture.

    .PARAMETER WorkRoot
        Empty scratch directory that receives the payload inputs.

    .PARAMETER Destination
        Path of the payload archive to create.

    .EXAMPLE
        $manifest = New-RemoteSourcePayload -RepoRoot $repo -WorkRoot $scratch -Destination (Join-Path $scratch 'payload.tar.gz')
        Captures a worktree before uploading it to the remote runner.

    .OUTPUTS
        System.Management.Automation.PSCustomObject. The source manifest; its digest is the proof
        the runner must echo back in result.json.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$RepoRoot,
        [Parameter(Mandatory)][string]$WorkRoot,
        [Parameter(Mandatory)][string]$Destination
    )

    $captureRoot = Join-Path $WorkRoot 'captured-workspace'
    [IO.Directory]::CreateDirectory($captureRoot) | Out-Null
    $manifest = Get-SourceSnapshotManifest -RepoRoot $RepoRoot -CaptureRoot $captureRoot
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $WorkRoot 'source-manifest.json') -Encoding utf8NoBOM
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'SourceSnapshot.psm1') -Destination (Join-Path $WorkRoot 'SourceSnapshot.psm1')
    Invoke-SnapshotGit $RepoRoot @('bundle', 'create', (Join-Path $WorkRoot 'repository.bundle'), '--all', 'HEAD') | Out-Null
    # ZIP is read entry-by-entry by the runner's verifier: no tar quoting, options or links.
    [IO.Compression.ZipFile]::CreateFromDirectory($captureRoot, (Join-Path $WorkRoot 'workspace.zip'))
    New-SourcePayloadArchive -Root $WorkRoot -Destination $Destination | Out-Null

    if ((Get-SourceSnapshotManifest -RepoRoot $RepoRoot).digest -cne $manifest.digest) {
        throw 'Source changed during capture; rerun once the worktree is quiet.'
    }
    $manifest
}

function Move-RemoteArtifacts {
    <#
    .SYNOPSIS
        Flattens downloaded artifacts out of the run-id blob prefix into the output directory.

    .DESCRIPTION
        az storage blob download-batch recreates the full blob name, and the runner names every
        blob "<runId>/...". Moving the prefix's children up means the returned directory is the
        one that holds result.json and test-results/*.trx (#3115). If the prefix is absent the
        staging root is moved verbatim rather than silently producing an empty directory.

    .PARAMETER StagingRoot
        Directory download-batch wrote into.

    .PARAMETER RunId
        Blob prefix to flatten.

    .PARAMETER Destination
        Directory that receives the artifacts.

    .EXAMPLE
        Move-RemoteArtifacts -StagingRoot $staging -RunId $runId -Destination $OutputPath
        Places a downloaded run where the facade expects its TRX files.

    .OUTPUTS
        System.String. The destination path.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$StagingRoot,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $prefixed = Join-Path $StagingRoot $RunId
    $source = if (Test-Path -LiteralPath $prefixed -PathType Container) { $prefixed } else { $StagingRoot }
    if (-not (Test-Path -LiteralPath $source -PathType Container)) { return $Destination }

    foreach ($item in @(Get-ChildItem -LiteralPath $source -Force)) {
        if ($source -eq $StagingRoot -and $item.Name -eq $RunId) { continue }
        $target = Join-Path $Destination $item.Name
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
        Move-Item -LiteralPath $item.FullName -Destination $target -Force
    }
    $Destination
}

Export-ModuleMember -Function New-RemoteSourcePayload, Move-RemoteArtifacts
