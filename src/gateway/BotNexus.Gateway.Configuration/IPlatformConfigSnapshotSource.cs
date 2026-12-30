namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Hands out one consistent <see cref="PlatformConfigSnapshot"/> per operation over the hot-reloading
/// platform configuration, and tells whether a snapshot is still current.
/// </summary>
/// <remarks>
/// <para>
/// Take one snapshot at the start of an operation and pass it (or values read from it) down. Never
/// re-read the live configuration mid-operation: two reads may straddle a reload and pair values from
/// two configurations.
/// </para>
/// <para>
/// Recheck currency only at a commit point, where a stale result would be kept, published or paired
/// with another authority's answer. Scope the check to what the operation depends on, so an unrelated
/// edit does not invalidate it. Never check and then act across a lock release or an <c>await</c>: the
/// configuration can reload in between, so recheck after the work whose result is kept.
/// </para>
/// </remarks>
public interface IPlatformConfigSnapshotSource
{
    /// <summary>
    /// Reads the live configuration once and returns it with its generation. The snapshot never
    /// observes a later reload.
    /// </summary>
    PlatformConfigSnapshot Current { get; }

    /// <summary>
    /// <c>true</c> while the live configuration is still the instance <paramref name="snapshot"/> holds. A
    /// reload that publishes a new instance counts even when its values are identical; use the scoped
    /// overload to ignore it. A notification for the instance already observed does not count. O(1): a
    /// reference and generation compare.
    /// </summary>
    /// <param name="snapshot">A snapshot this source handed out.</param>
    /// <exception cref="ArgumentException"><paramref name="snapshot"/> came from another source.</exception>
    bool IsCurrent(PlatformConfigSnapshot snapshot);

    /// <summary>
    /// <c>true</c> while no reload has changed what <paramref name="scope"/> covers since
    /// <paramref name="snapshot"/> was taken. Monotonic: once <c>false</c>, it stays <c>false</c>, even if
    /// a later reload restores the captured values, because a read in between may have seen the other
    /// configuration.
    /// </summary>
    /// <param name="snapshot">A snapshot this source handed out.</param>
    /// <param name="scope">The part of the configuration the caller depends on.</param>
    /// <exception cref="ArgumentException"><paramref name="snapshot"/> came from another source.</exception>
    bool IsCurrent(PlatformConfigSnapshot snapshot, PlatformConfigScope scope);
}
