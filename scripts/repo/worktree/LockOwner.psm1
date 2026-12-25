<#
.SYNOPSIS
    Owner records and liveness classification for BotNexus lock files.

.DESCRIPTION
    A lock file left by a killed process must be distinguishable from one held by a live owner
    (issues #2393, #2409). Each record stores the owner PID and process start time so a later
    process can classify the holder as Alive, Dead, Reused (PID recycled) or Unknown.
    WorktreeRemoval.psm1 uses these helpers to decide whether a git worktree lock may be reclaimed.
#>

Set-StrictMode -Version Latest
function ConvertTo-BotNexusLockOwnerRecord {
    <#
    .SYNOPSIS
        Builds the owner metadata record written into a BotNexus lock file.

    .DESCRIPTION
        Issue #2393: the lock file carried no owner information, so a file left behind by a
        killed worker was indistinguishable from a lock held by a healthy owner.
        Recording the PID *and* the owning process start time lets a later process classify
        the holder, including the PID-reuse case where the recorded PID is alive but belongs
        to a completely different process.

    .PARAMETER OwnerProcessId
        Process id to record. Defaults to the current process.

    .OUTPUTS
        PSCustomObject with Pid, ProcessStartUtc, Machine and AcquiredUtc.
    #>
    [CmdletBinding()]
    param([int]$OwnerProcessId = $PID)

    $startUtc = $null
    try {
        $owner = Get-Process -Id $OwnerProcessId -ErrorAction Stop
        $startUtc = $owner.StartTime.ToUniversalTime().ToString('o')
    }
    catch {
        # A process we cannot inspect still gets a record; the liveness check treats a
        # missing start time as ambiguous and fails closed rather than reaping blindly.
        $startUtc = $null
    }

    [pscustomobject]@{
        Pid             = $OwnerProcessId
        ProcessStartUtc = $startUtc
        Machine         = [Environment]::MachineName
        AcquiredUtc     = [DateTime]::UtcNow.ToString('o')
    }
}

function Test-BotNexusLockOwnerAlive {
    <#
    .SYNOPSIS
        Classifies a recorded lock owner as Alive, Dead, Reused or Unknown.

    .DESCRIPTION
        Reclaiming a lock is only safe if the caller can tell "the owner is
        gone" from "the owner is still validating". Three signals matter (issue #2393):

        * the PID no longer exists            -> Dead, safe to reclaim;
        * the PID exists but its start time does not match the recorded one -> Reused,
          i.e. the original owner died and the operating system handed its id to an
          unrelated process, so the lock is equally stale;
        * the PID exists with a matching start time -> Alive, and the lock MUST still block.

        Anything we cannot classify (unreadable record, inaccessible process, a record from
        another machine) returns Unknown and the caller fails closed, because incorrectly
        reclaiming a live holder would let two owners act on the same resource.

    .PARAMETER Owner
        The owner record read back from the lock file.

    .OUTPUTS
        String: 'Alive', 'Dead', 'Reused' or 'Unknown'.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowNull()][object]$Owner)

    if ($null -eq $Owner) { return 'Unknown' }

    $ownerPid = 0
    if (-not ($Owner.PSObject.Properties.Name -contains 'Pid') -or -not [int]::TryParse([string]$Owner.Pid, [ref]$ownerPid) -or $ownerPid -le 0) {
        return 'Unknown'
    }

    $machine = if ($Owner.PSObject.Properties.Name -contains 'Machine') { [string]$Owner.Machine } else { '' }
    if (-not [string]::IsNullOrWhiteSpace($machine) -and $machine -ne [Environment]::MachineName) {
        # A record from another host says nothing about local liveness; fail closed.
        return 'Unknown'
    }

    $process = Get-Process -Id $ownerPid -ErrorAction SilentlyContinue
    if ($null -eq $process) { return 'Dead' }

    if (-not ($Owner.PSObject.Properties.Name -contains 'ProcessStartUtc')) { return 'Unknown' }
    $rawStart = $Owner.ProcessStartUtc
    if ($null -eq $rawStart) { return 'Unknown' }

    # ConvertFrom-Json rehydrates an ISO-8601 string as a [DateTime], so the record may
    # arrive as either type depending on how the caller built it. Accept both rather than
    # stringifying, because stringifying a DateTime yields a culture-specific form that no
    # longer round-trips and would misclassify a live owner as a reused PID.
    $parsedStart = [DateTime]::MinValue
    if ($rawStart -is [DateTime]) {
        $parsedStart = $rawStart
    }
    elseif ($rawStart -is [DateTimeOffset]) {
        $parsedStart = $rawStart.UtcDateTime
    }
    else {
        $recordedStart = [string]$rawStart
        if ([string]::IsNullOrWhiteSpace($recordedStart)) { return 'Unknown' }
        if (-not [DateTime]::TryParse($recordedStart, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind, [ref]$parsedStart)) {
            return 'Unknown'
        }
    }
    if ($parsedStart -eq [DateTime]::MinValue) { return 'Unknown' }
    if ($parsedStart.Kind -eq [DateTimeKind]::Unspecified) {
        $parsedStart = [DateTime]::SpecifyKind($parsedStart, [DateTimeKind]::Utc)
    }

    try { $actualStart = $process.StartTime.ToUniversalTime() }
    catch { return 'Unknown' }

    # One second of tolerance: the recorded value round-trips through ISO-8601 text and
    # Windows reports sub-second precision that is not always stable across APIs.
    if ([Math]::Abs(($actualStart - $parsedStart.ToUniversalTime()).TotalSeconds) -gt 1) { return 'Reused' }

    return 'Alive'
}

function Read-BotNexusLockOwner {
    <#
    .SYNOPSIS
        Reads the owner record out of a lock file without taking the lock.

    .DESCRIPTION
        Opened with the widest possible sharing so it also works while a live holder still
        has the file open; that is exactly the case where the blocked-path diagnostic needs
        to name who is holding the lock. Returns $null when there is no readable record.

    .PARAMETER LockPath
        Path to the lock file.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$LockPath)

    if (-not (Test-Path -LiteralPath $LockPath -PathType Leaf)) { return $null }
    try {
        $stream = [IO.File]::Open($LockPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
        try {
            $reader = [IO.StreamReader]::new($stream)
            $text = $reader.ReadToEnd()
        }
        finally { $stream.Dispose() }
    }
    catch { return $null }

    if ([string]::IsNullOrWhiteSpace($text)) { return $null }
    try { return ($text | ConvertFrom-Json) } catch { return $null }
}

Export-ModuleMember -Function ConvertTo-BotNexusLockOwnerRecord, Test-BotNexusLockOwnerAlive, Read-BotNexusLockOwner
