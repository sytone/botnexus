<#
.SYNOPSIS
Routes the legacy browser selection to an isolated target adapter.
.DESCRIPTION
Testing policy: docs/development/running-tests.md. Browser/gateway cases never
execute on the host. The unified result contract supersedes console-only counters.
.PARAMETER Project
Focused browser project.
.PARAMETER Configuration
Debug configuration supported by the target worker.
.PARAMETER NoBuild
Unsupported: the adapter establishes exact-candidate build evidence.
.PARAMETER Filter
Focused VSTest filter.
.PARAMETER ContainerConnection
Explicit dedicated Docker/Podman connection/context.
.PARAMETER ContainerImage
Toolchain image with required browser dependencies.
.EXAMPLE
./Invoke-E2ETests.ps1 -ContainerConnection test-machine -ContainerImage browser-toolchain
.OUTPUTS
Unified result evidence and nonzero exit for missing, failed or skipped tests.
#>
[CmdletBinding()]
param(
    [string]$Project = 'tests/integration/BotNexus.Integration.E2E.Tests/BotNexus.Integration.E2E.Tests.csproj',
    [string]$Configuration = 'Debug',
    [switch]$NoBuild,
    [string]$Filter = '',
    [string]$ContainerConnection = $env:BOTNEXUS_TEST_CONTAINER_CONNECTION,
    [string]$ContainerImage = $env:BOTNEXUS_TEST_CONTAINER_IMAGE
)
$ErrorActionPreference = 'Stop'
if ($NoBuild -or $Configuration -ne 'Debug') { throw 'This compatibility route requires exact-candidate Debug build evidence; no stale assembly reuse or configuration fallback.' }
& (Join-Path $PSScriptRoot 'test.ps1') -Scope focused -Target local-container -Project $Project -Filter $Filter `
    -ContainerConnection $ContainerConnection -ContainerImage $ContainerImage
exit $LASTEXITCODE
