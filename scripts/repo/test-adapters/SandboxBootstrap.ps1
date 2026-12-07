<#
.SYNOPSIS
Restores exact source and runs the application worker inside a new Windows Sandbox.
.DESCRIPTION
Internal transport bootstrap, not a host test entry point. Policy: docs/development/running-tests.md.
.PARAMETER TimeoutSeconds
Remaining bounded guest budget, including offline build and execution.
#>
[CmdletBinding()]
param([int]$TimeoutSeconds)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or $env:USERNAME -cne 'WDAGUtilityAccount' -or
    -not (Test-Path -LiteralPath 'C:\input\request.json')) { throw 'This bootstrap is restricted to the adapter-owned Windows Sandbox guest.' }
$output = 'C:\evidence'
$request = Get-Content -LiteralPath 'C:\input\request.json' -Raw | ConvertFrom-Json
$done = [pscustomobject]@{ runId = $request.runId; status = 'failed'; failureReason = $null }
$clock = [Diagnostics.Stopwatch]::StartNew()
Start-Transcript -LiteralPath (Join-Path $output 'bootstrap.log') | Out-Null
try {
    $network = @([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() | Where-Object {
        $_.OperationalStatus -eq [Net.NetworkInformation.OperationalStatus]::Up -and
        $_.NetworkInterfaceType -ne [Net.NetworkInformation.NetworkInterfaceType]::Loopback
    })
    if ($network.Count -ne 0) { throw 'Sandbox networking is active; no build or test execution is permitted.' }
    $env:PATH = 'C:\input\toolchain\dotnet;C:\input\toolchain\git\cmd;C:\input\toolchain\node;C:\input\toolchain\pwsh;' + $env:PATH
    $env:DOTNET_CLI_HOME = 'C:\sandbox-home'
    $env:HOME = 'C:\sandbox-home'
    $env:NUGET_PACKAGES = 'C:\sandbox-cache\packages'
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:PLAYWRIGHT_BROWSERS_PATH = 'C:\input\toolchain\browsers'
    & git clone 'C:\input\repository.bundle' 'C:\source'
    if ($LASTEXITCODE -ne 0) { throw 'Sandbox standalone clone failed.' }
    & git -C 'C:\source' checkout --detach $request.candidate.head
    if ($LASTEXITCODE -ne 0) { throw 'Sandbox candidate checkout failed.' }
    Import-Module 'C:\input\SourceSnapshot.psm1' -Force
    $manifest = Get-Content -LiteralPath 'C:\input\source-manifest.json' -Raw | ConvertFrom-Json
    $sourceProof = Restore-SourceSnapshot -Root 'C:\source' -Archive 'C:\input\workspace.zip' -Manifest $manifest -RunId $request.runId
    $head = (& git -C 'C:\source' rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $head -cne $request.candidate.head) { throw 'Sandbox checkout HEAD changed.' }
    [pscustomobject]@{
        version = 1; runId = $request.runId; head = $head; digest = $sourceProof.digest
        verified = $sourceProof.verified; guestUser = $env:USERNAME; networkAdaptersUp = $network.Count
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'sandbox-ready.json') -Encoding utf8NoBOM
    # MSBuild SDK resolution happens before RestoreConfigFile is evaluated. The
    # fresh guest's default NuGet config must also select the offline feed.
    $nugetConfig = Join-Path $env:APPDATA 'NuGet\NuGet.Config'
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($nugetConfig)) | Out-Null
    Set-Content -LiteralPath $nugetConfig -Encoding utf8NoBOM -Value @'
<configuration>
<packageSources><clear/><add key="offline" value="C:\input\toolchain\feed"/></packageSources>
<packageSourceMapping><clear/><packageSource key="offline"><package pattern="*"/></packageSource></packageSourceMapping>
</configuration>
'@
    $worker = 'C:\source\scripts\repo\test-adapters\ContainerWorker.ps1'
    foreach ($phase in $(if ($request.buildOnly) { @('build') } else { @('build', 'test') })) {
        $remaining = $TimeoutSeconds - [int][Math]::Ceiling($clock.Elapsed.TotalSeconds) - 10
        if ($remaining -le 0) { throw 'Sandbox guest deadline expired.' }
        & 'C:\input\toolchain\pwsh\pwsh.exe' -NoProfile -File $worker -RequestPath 'C:\input\request.json' `
            -Phase $phase -OutputPath $output -TimeoutSeconds $remaining -RestoreConfigPath $nugetConfig
        if ($LASTEXITCODE -ne 0) { throw "Sandbox application worker failed in $phase (exit $LASTEXITCODE)." }
    }
    $done.status = 'completed'
}
catch { $done.failureReason = $_.Exception.Message; Write-Warning $done.failureReason }
finally {
    $done | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'sandbox-done.json') -Encoding utf8NoBOM
    Stop-Transcript | Out-Null
    # This command exists only in the checked guest branch; close the disposable VM.
    & shutdown.exe /s /t 0
    if ($LASTEXITCODE -ne 0) { throw 'Sandbox guest shutdown failed; inspect the owned client cleanup.' }
}
