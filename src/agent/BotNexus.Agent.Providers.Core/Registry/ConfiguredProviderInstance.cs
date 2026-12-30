namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The provider-neutral projection of one provider instance the operator configured. Hosts build
/// these from their own configuration so provider packages can decide which instances they own
/// (by <see cref="Type"/>) without referencing host configuration types.
/// </summary>
/// <param name="Name">The provider-instance key the operator chose; also the model-registry key.</param>
/// <param name="Type">The declared provider type, or <c>null</c> when the instance relies on its name.</param>
/// <param name="Enabled">Whether the instance is enabled.</param>
/// <param name="Host">The configured authentication authority host, or <c>null</c> when none is set.</param>
/// <param name="BaseUrl">The configured API base URL override, or <c>null</c> when none is set.</param>
public sealed record ConfiguredProviderInstance(
    string Name,
    string? Type,
    bool Enabled,
    string? Host,
    string? BaseUrl)
{
    /// <summary>
    /// The chat API kind the operator selected for this instance, or <c>null</c> when none is set.
    /// A provider that serves several API kinds uses it to refuse a configuration it cannot honour.
    /// </summary>
    public string? ChatApi { get; init; }

    /// <summary>
    /// The configured authentication mode, or <c>null</c> when the provider's default applies. A
    /// provider only attributes calls to an account under the mode it declares for that purpose.
    /// </summary>
    public string? AuthenticationMode { get; init; }

    /// <summary>
    /// Finds an instance by name, preferring an exact match and then a case-insensitive one: the
    /// same lookup the host's configuration uses, so a provider package and the host never disagree
    /// about which configuration an instance key names. Returns <c>null</c> when none matches.
    /// </summary>
    /// <param name="instances">The configured instances, in configuration order.</param>
    /// <param name="name">The provider-instance key.</param>
    public static ConfiguredProviderInstance? Find(IReadOnlyList<ConfiguredProviderInstance> instances, string name)
    {
        ArgumentNullException.ThrowIfNull(instances);
        if (string.IsNullOrWhiteSpace(name))
            return null;

        return instances.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.Ordinal))
            ?? instances.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}
