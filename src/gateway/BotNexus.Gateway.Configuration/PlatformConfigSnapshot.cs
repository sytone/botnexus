namespace BotNexus.Gateway.Configuration;

/// <summary>
/// One read of the platform configuration, taken by <see cref="IPlatformConfigSnapshotSource.Current"/>
/// at the start of an operation so every step of that operation sees the same configuration.
/// </summary>
/// <remarks>
/// Treat <see cref="Config"/> as read-only: it is the instance the live configuration published, shared
/// with every other holder of the same generation.
/// </remarks>
public sealed class PlatformConfigSnapshot
{
    internal PlatformConfigSnapshot(
        IPlatformConfigSnapshotSource source,
        PlatformConfig config,
        long generation,
        long sectionClock,
        IReadOnlyDictionary<string, long> providerGenerations)
    {
        Source = source;
        Config = config;
        Generation = generation;
        SectionClock = sectionClock;
        ProviderGenerations = providerGenerations;
    }

    /// <summary>The configuration the operation reads, and the only one it may read.</summary>
    public PlatformConfig Config { get; }

    /// <summary>
    /// The source's generation when the snapshot was taken. Generations only increase: a later
    /// snapshot from the same source never has a smaller one, and equal generations mean the same
    /// configuration.
    /// </summary>
    public long Generation { get; }

    internal IPlatformConfigSnapshotSource Source { get; }

    // The section clock at capture, so a provider instance declared only later counts as changed.
    internal long SectionClock { get; }

    // The generation each declared provider instance had at capture, keyed case-insensitively.
    internal IReadOnlyDictionary<string, long> ProviderGenerations { get; }
}
