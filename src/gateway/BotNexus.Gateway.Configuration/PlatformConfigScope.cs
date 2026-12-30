namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The part of the platform configuration an operation depends on, so
/// <see cref="IPlatformConfigSnapshotSource.IsCurrent(PlatformConfigSnapshot, PlatformConfigScope)"/>
/// invalidates the operation only when that part changes.
/// </summary>
public abstract record PlatformConfigScope
{
    private PlatformConfigScope()
    {
    }

    /// <summary>Any reload that publishes a new configuration instance, even one with identical values.</summary>
    public static PlatformConfigScope Whole { get; } = new WholeConfiguration();

    /// <summary>
    /// The declaration of one provider instance, matched case-insensitively. A key the snapshot does not
    /// declare stays current until a reload declares it. A reload that rewrites the declaration with
    /// identical values does not count.
    /// </summary>
    /// <param name="key">The provider instance key.</param>
    public static PlatformConfigScope ProviderInstance(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new ProviderInstanceDeclaration(key);
    }

    internal sealed record WholeConfiguration : PlatformConfigScope;

    internal sealed record ProviderInstanceDeclaration(string Key) : PlatformConfigScope;
}
