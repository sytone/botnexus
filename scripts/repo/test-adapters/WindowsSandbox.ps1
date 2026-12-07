function Invoke-WindowsSandboxTestAdapter {
    param($Result)
    $Result.execution = [pscustomobject]@{ technology = 'Windows Sandbox'; qualified = $false }
    throw 'Windows Sandbox is a separate target, not Docker/Podman. No qualified source/evidence transport with disabled host mappings, clipboard and live-gateway networking is configured. Execution is blocked; use local-container or remote-container explicitly.'
}
