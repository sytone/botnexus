<#
.SYNOPSIS
Routes the legacy gateway subset to isolated execution.
.DESCRIPTION
Testing policy: docs/development/running-tests.md. This compatibility selection
cannot authorize host execution or certify CORE.
.PARAMETER ContainerConnection
Explicit dedicated container connection.
.PARAMETER ContainerImage
Container-owned toolchain image.
.EXAMPLE
./Invoke-GatewayTestsWithFirewall.ps1 -ContainerConnection test-machine -ContainerImage test-toolchain
.OUTPUTS
Unified focused evidence and process exit code.
#>
[CmdletBinding()]
param(
    [string]$ContainerConnection = $env:BOTNEXUS_TEST_CONTAINER_CONNECTION,
    [string]$ContainerImage = $env:BOTNEXUS_TEST_CONTAINER_IMAGE
)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'test.ps1') -Scope focused -Target local-container `
    -Project 'tests/gateway/BotNexus.Gateway.Tests/BotNexus.Gateway.Tests.csproj' `
    -ContainerConnection $ContainerConnection -ContainerImage $ContainerImage
exit $LASTEXITCODE
