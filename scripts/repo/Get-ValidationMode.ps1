Set-StrictMode -Version Latest

function Get-BotNexusValidationModeEnvironment {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param()

    $values = [ordered]@{}
    foreach ($scope in @('Process', 'User', 'Machine')) {
        try {
            $values[$scope] = [Environment]::GetEnvironmentVariable('BOTNEXUS_VALIDATION_MODE', $scope)
        }
        catch [PlatformNotSupportedException] {
            $values[$scope] = $null
        }
    }
    return $values
}

function Get-BotNexusLegacyFallbackEnvironment {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param()

    $values = [ordered]@{}
    foreach ($scope in @('Process', 'User', 'Machine')) {
        try {
            $values[$scope] = [Environment]::GetEnvironmentVariable('BOTNEXUS_VALIDATION_LOCAL_FALLBACK', $scope)
        }
        catch [PlatformNotSupportedException] {
            $values[$scope] = $null
        }
    }
    return $values
}

function Resolve-BotNexusValidationMode {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [string]$RequestedMode,
        [switch]$LocalFallback,
        [System.Collections.IDictionary]$EnvironmentValues = (Get-BotNexusValidationModeEnvironment),
        # Injected alongside $EnvironmentValues so callers (notably the self-test) can be
        # made fully independent of ambient Process/User/Machine configuration (#2400).
        [System.Collections.IDictionary]$LegacyFallbackValues = (Get-BotNexusLegacyFallbackEnvironment)
    )

    if ($LocalFallback -and -not [string]::IsNullOrWhiteSpace($RequestedMode)) {
        throw '-LocalFallback cannot be combined with -ValidationMode.'
    }

    if ($LocalFallback) { return 'local' }

    $candidate = $RequestedMode
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        foreach ($scope in @('Process', 'User', 'Machine')) {
            if ($EnvironmentValues.Contains($scope) -and -not [string]::IsNullOrWhiteSpace([string]$EnvironmentValues[$scope])) {
                $candidate = [string]$EnvironmentValues[$scope]
                break
            }
        }
    }

    # Preserve the previous hook escape hatch while callers migrate to the named selector.
    if ([string]::IsNullOrWhiteSpace($candidate)) {
        foreach ($scope in @('Process', 'User', 'Machine')) {
            if ($LegacyFallbackValues.Contains($scope) -and [string]$LegacyFallbackValues[$scope] -eq '1') { return 'local' }
        }
    }

    # Preserve the remote default introduced after #2158. The compatibility selector
    # does not qualify host execution; targets and safety belong to docs/development/running-tests.md.
    if ([string]::IsNullOrWhiteSpace($candidate)) { return 'remote' }
    $normalized = $candidate.Trim().ToLowerInvariant()
    if ($normalized -notin @('local', 'remote')) {
        # Do not include the supplied value: environment content can be sensitive.
        throw 'BOTNEXUS_VALIDATION_MODE must be either local or remote.'
    }
    return $normalized
}
