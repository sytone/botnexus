<#
.SYNOPSIS
    Runs BotNexus browser tests in the remote Azure Container Apps job and returns its results.

.DESCRIPTION
    Self-contained client for the remote runner image. Every helper it needs lives in this
    adapter folder. It captures the exact worktree into a source payload, uploads it with the
    signed-in Azure CLI identity, starts one execution of the existing job pinned to an
    immutable image digest, waits for it, downloads the artifacts and returns the TRX files
    through the facade's result contract. No keys, SAS tokens or connection strings are used.

    The job is selected by BOTNEXUS_BUILDTEST_SUBSCRIPTION_ID, BOTNEXUS_BUILDTEST_RESOURCE_GROUP,
    BOTNEXUS_BUILDTEST_STORAGE_ACCOUNT and BOTNEXUS_BUILDTEST_JOB_NAME. The runner image's own
    infrastructure is maintained outside this repository.

.PARAMETER Scope
    Facade scope. Only unfiltered browser scope maps to a runner mode.

.PARAMETER Environment
    Facade environment name, echoed in the result.

.PARAMETER Project
    Not supported remotely.

.PARAMETER ProjectsFile
    Not supported remotely.

.PARAMETER Filter
    Not supported remotely.

.PARAMETER WorktreePath
    Worktree whose exact state is sent to the runner.

.PARAMETER OutputPath
    Directory that receives the downloaded artifacts and the facade result.

.PARAMETER Configuration
    Build configuration; the runner builds Debug only.

.PARAMETER NoBuild
    Not supported remotely; the runner always builds the captured source.

.EXAMPLE
    ./scripts/repo/test/Invoke-Tests.ps1 -Scope browser -Environment remote-container
    Runs the quarantined browser suite remotely when the local machine cannot host it.

.OUTPUTS
    System.Management.Automation.PSCustomObject. The facade test result.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Scope,
    [Parameter(Mandatory)][string]$Environment,
    [string]$Project,
    [string]$ProjectsFile,
    [string]$Filter,
    [Parameter(Mandatory)][string]$WorktreePath,
    [Parameter(Mandatory)][string]$OutputPath,
    [string]$Configuration = 'Debug',
    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Scope -ne 'browser' -or $Project -or $ProjectsFile -or $Filter -or $NoBuild -or $Configuration -ne 'Debug') {
    throw 'The remote runner maps only unfiltered browser scope exactly. Use local-container for every other scope.'
}

Import-Module (Join-Path $PSScriptRoot 'RemoteContainer.psm1') -Force

$settings = [ordered]@{
    BOTNEXUS_BUILDTEST_SUBSCRIPTION_ID = $env:BOTNEXUS_BUILDTEST_SUBSCRIPTION_ID
    BOTNEXUS_BUILDTEST_RESOURCE_GROUP = $env:BOTNEXUS_BUILDTEST_RESOURCE_GROUP
    BOTNEXUS_BUILDTEST_STORAGE_ACCOUNT = $env:BOTNEXUS_BUILDTEST_STORAGE_ACCOUNT
    BOTNEXUS_BUILDTEST_JOB_NAME = $env:BOTNEXUS_BUILDTEST_JOB_NAME
}
$missing = @($settings.GetEnumerator() | Where-Object { [string]::IsNullOrWhiteSpace([string]$_.Value) } | ForEach-Object Key)
if ($missing.Count -gt 0) { throw "Missing remote-container settings: $($missing -join ', ')." }
$subscriptionId = $settings.BOTNEXUS_BUILDTEST_SUBSCRIPTION_ID
$resourceGroup = $settings.BOTNEXUS_BUILDTEST_RESOURCE_GROUP
$storageAccount = $settings.BOTNEXUS_BUILDTEST_STORAGE_ACCOUNT
$jobName = $settings.BOTNEXUS_BUILDTEST_JOB_NAME
$runnerMode = 'playwright'
# Must stay within the job's deployed replica timeout; the runner ends its own test phase
# inside this budget so it can still upload artifacts (#3305).
$replicaTimeoutMinutes = 20

function Invoke-AzJson([string[]]$Arguments) {
    $output = & az @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "az $($Arguments[0..1] -join ' ') failed:`n$($output -join [Environment]::NewLine)" }
    ($output -join [Environment]::NewLine) | ConvertFrom-Json
}

function Invoke-Az([string[]]$Arguments) {
    & az @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "az $($Arguments[0..2] -join ' ') failed." }
}

$repoRoot = (& git -C $WorktreePath rev-parse --show-toplevel).Trim()
$runId = '{0}-{1}' -f [DateTime]::UtcNow.ToString('yyyyMMddHHmmss'), [Guid]::NewGuid().ToString('N').Substring(0, 8)
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) "botnexus-remote-$runId"
$artifactPath = Join-Path $OutputPath 'remote'
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

$exitCode = 1
$validationComplete = $false
$sourceBlob = "$runId/source.tar.gz"
$uploaded = $false
try {
    $account = Invoke-AzJson @('account', 'show', '--subscription', $subscriptionId, '-o', 'json')
    if ($account.environmentName -cne 'AzureCloud') { throw "Unsupported Azure environment: $($account.environmentName)" }

    $jobUrl = "https://management.azure.com/subscriptions/$subscriptionId/resourceGroups/$resourceGroup/providers/Microsoft.App/jobs/$jobName"
    $job = Invoke-AzJson @('rest', '--method', 'get', '--url', "${jobUrl}?api-version=2024-03-01")
    $template = $job.properties.template
    if (@($template.containers).Count -ne 1) { throw 'The remote job must define exactly one container.' }
    $container = $template.containers[0]

    # Pin the execution to an immutable digest so a tag moved mid-run cannot change the runner.
    $image = [string]$container.image
    if ($image -cnotmatch '^[^@]+@sha256:[0-9a-f]{64}$') {
        if ($image -cnotmatch '^(?<registry>[a-z0-9.-]+)\.azurecr\.io/(?<repository>[a-z0-9/._-]+):(?<tag>[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})$') {
            throw 'The remote job image must be digest-pinned or a resolvable Azure registry tag.'
        }
        $registry = $Matches.registry
        $repository = $Matches.repository
        $metadata = Invoke-AzJson @('acr', 'manifest', 'show-metadata', '--registry', $registry, '--name', "${repository}:$($Matches.tag)", '--only-show-errors', '-o', 'json')
        if ([string]$metadata.digest -cnotmatch '^sha256:[0-9a-f]{64}$') { throw 'The registry did not resolve an immutable image digest.' }
        $image = "$registry.azurecr.io/$repository@$($metadata.digest)"
    }
    $container.image = $image

    $managedIdentityClientId = ($container.env | Where-Object name -EQ 'AZURE_CLIENT_ID' | Select-Object -First 1).value
    if ([string]::IsNullOrWhiteSpace($managedIdentityClientId)) { throw 'The job template does not expose its managed-identity client ID.' }

    $payload = Join-Path $tempRoot 'payload.tar.gz'
    $manifest = New-RemoteSourcePayload -RepoRoot $repoRoot -WorkRoot $tempRoot -Destination $payload
    Invoke-Az @('storage', 'blob', 'upload', '--subscription', $subscriptionId, '--account-name', $storageAccount, '--container-name', 'sources',
        '--name', $sourceBlob, '--file', $payload, '--auth-mode', 'login', '--overwrite', 'true', '--only-show-errors')
    $uploaded = $true

    $blobRoot = "https://$storageAccount.blob.core.windows.net"
    $container.env = @(
        @{ name = 'AZURE_CLIENT_ID'; value = $managedIdentityClientId }
        @{ name = 'RUN_ID'; value = $runId }
        @{ name = 'SOURCE_BLOB_URL'; value = "$blobRoot/sources/$sourceBlob" }
        @{ name = 'ARTIFACT_BLOB_URL'; value = "$blobRoot/artifacts/$runId" }
        @{ name = 'TEST_MODE'; value = $runnerMode }
        @{ name = 'RUNNER_IMAGE'; value = $image }
        @{ name = 'BASE_REF'; value = 'origin/main' }
        @{ name = 'REPLICA_TIMEOUT_SECONDS'; value = [string]($replicaTimeoutMinutes * 60) }
    )
    $bodyPath = Join-Path $tempRoot 'start.json'
    @{ containers = $template.containers } | ConvertTo-Json -Depth 30 -Compress | Set-Content -LiteralPath $bodyPath -Encoding utf8NoBOM
    $execution = Invoke-AzJson @('rest', '--method', 'post', '--url', "${jobUrl}/start?api-version=2024-03-01", '--body', "@$bodyPath")
    $executionName = if ($execution.PSObject.Properties['name']) { $execution.name } else { $execution.id.Split('/')[-1] }
    Write-Information "Started remote execution $executionName (run $runId)." -InformationAction Continue

    $executionUrl = "${jobUrl}/executions/${executionName}?api-version=2024-03-01"
    do {
        Start-Sleep -Seconds 15
        $status = Invoke-AzJson @('rest', '--method', 'get', '--url', $executionUrl)
        Write-Information "Execution status: $($status.properties.status)" -InformationAction Continue
    } while ($status.properties.status -in @('Running', 'Processing', 'Unknown'))

    $staging = Join-Path $tempRoot 'artifacts'
    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    Invoke-Az @('storage', 'blob', 'download-batch', '--subscription', $subscriptionId, '--account-name', $storageAccount, '--source', 'artifacts',
        '--destination', $staging, '--pattern', "$runId/*", '--auth-mode', 'login', '--overwrite', 'true', '--only-show-errors')
    Move-RemoteArtifacts -StagingRoot $staging -RunId $runId -Destination $artifactPath | Out-Null

    $resultPath = Join-Path $artifactPath 'result.json'
    $result = if (Test-Path -LiteralPath $resultPath -PathType Leaf) { Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json } else { $null }
    if ($status.properties.status -eq 'Succeeded' -and $null -ne $result) {
        $exitCode = [int]$result.exitCode
        if ($exitCode -eq 0) {
            Assert-SourceSnapshotResult -Result $result -Digest $manifest.digest -RunId $runId -Mode $runnerMode
            $validationComplete = $true
        }
    }
    else {
        Write-Warning "Remote execution ended as $($status.properties.status); result.json present: $($null -ne $result). Artifacts: $artifactPath"
    }

    Invoke-Az @('storage', 'blob', 'delete-batch', '--subscription', $subscriptionId, '--account-name', $storageAccount, '--source', 'artifacts',
        '--pattern', "$runId/*", '--auth-mode', 'login', '--only-show-errors')
}
catch {
    $exitCode = 1
    $validationComplete = $false
    Write-Warning "Remote test run failed: $($_.Exception.Message)"
}
finally {
    if ($uploaded) {
        & az storage blob delete --subscription $subscriptionId --account-name $storageAccount --container-name sources --name $sourceBlob --auth-mode login --only-show-errors | Out-Null
    }
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}

$trxPaths = @(Get-ChildItem -LiteralPath $artifactPath -Filter '*.trx' -Recurse -File -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty FullName)
New-BotNexusTestResult -Scope $Scope -Environment $Environment -ExitCode $exitCode `
    -OutputPath $OutputPath -TrxPaths $trxPaths -ValidationComplete $validationComplete
