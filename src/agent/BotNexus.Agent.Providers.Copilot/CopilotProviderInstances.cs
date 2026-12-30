using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Resolves which configured provider instances are Copilot instances and which authority each is
/// bound to, from the provider-neutral <see cref="ConfiguredProviderInstance"/> projection. This is
/// the Copilot package's single reading of instance configuration, so the catalogue and the service
/// bindings agree with each other and with the host's credential lookup.
/// </summary>
public static class CopilotProviderInstances
{
    /// <summary>The canonical Copilot instance key, served whenever no other provider owns it.</summary>
    public const string Canonical = "github-copilot";

    /// <summary>The legacy alias of <see cref="Canonical"/>.</summary>
    public const string LegacyAlias = "copilot";

    /// <summary>
    /// <c>true</c> when <paramref name="value"/> names the Copilot provider type (or one of its
    /// canonical instance keys), case-insensitively.
    /// </summary>
    /// <param name="value">A provider type or instance key.</param>
    public static bool IsCopilotType(string? value) =>
        string.Equals(value, Canonical, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, LegacyAlias, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lists the Copilot instances to serve: the canonical instance first, then every enabled
    /// instance declared with the Copilot type in configuration order, excluding the canonical keys
    /// and case-insensitive duplicates. While another provider owns <see cref="Canonical"/>, the two
    /// canonical keys are no longer one instance, so the canonical key is not served and an enabled
    /// <see cref="LegacyAlias"/> configured as Copilot is served as its own instance instead.
    /// </summary>
    /// <param name="configured">Every configured provider instance, in configuration order.</param>
    public static IReadOnlyList<string> Enumerate(IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        var instances = new List<string>();
        if (IsCopilotInstance(configured, Canonical))
            instances.Add(Canonical);
        else if (ConfiguredProviderInstance.Find(configured, LegacyAlias) is { Enabled: true } legacy
            && IsCopilotType(legacy.Type ?? legacy.Name))
            instances.Add(LegacyAlias);

        foreach (var instance in configured)
        {
            if (instance.Enabled &&
                string.Equals(instance.Type, Canonical, StringComparison.OrdinalIgnoreCase) &&
                !IsCopilotType(instance.Name) &&
                !instances.Contains(instance.Name, StringComparer.OrdinalIgnoreCase))
            {
                instances.Add(instance.Name);
            }
        }

        return instances;
    }

    /// <summary>
    /// Finds an instance's configuration: exact name, then case-insensitive, and for the canonical
    /// keys only, the other canonical key while that key is configured as Copilot. An alias configured
    /// for another provider is a separate instance, matching the host's credential lookup. Returns
    /// <c>null</c> when nothing is configured.
    /// </summary>
    /// <param name="configured">Every configured provider instance.</param>
    /// <param name="providerInstance">The instance key.</param>
    public static ConfiguredProviderInstance? FindConfiguration(
        IReadOnlyList<ConfiguredProviderInstance> configured,
        string providerInstance)
    {
        if (ConfiguredProviderInstance.Find(configured, providerInstance) is { } exact)
            return exact;

        foreach (var alias in EquivalentKeys(providerInstance))
        {
            if (ConfiguredProviderInstance.Find(configured, alias) is { } aliased && IsCopilotType(aliased.Type ?? aliased.Name))
                return aliased;
        }

        return null;
    }

    /// <summary>
    /// <c>true</c> when the instance is a Copilot instance: its configured type, or its key when no
    /// type is configured, names Copilot.
    /// </summary>
    /// <param name="configured">Every configured provider instance.</param>
    /// <param name="providerInstance">The instance key.</param>
    public static bool IsCopilotInstance(IReadOnlyList<ConfiguredProviderInstance> configured, string providerInstance)
        => !string.IsNullOrWhiteSpace(providerInstance)
            && IsCopilotType(FindConfiguration(configured, providerInstance)?.Type ?? providerInstance);

    /// <summary>
    /// Returns the authority the instance's configuration names, without consulting credentials:
    /// github.com when no host is set, or <c>null</c> when the configured host is invalid.
    /// </summary>
    /// <param name="configured">Every configured provider instance.</param>
    /// <param name="providerInstance">The instance key.</param>
    public static CopilotAuthority? ConfiguredAuthority(IReadOnlyList<ConfiguredProviderInstance> configured, string providerInstance)
        => !string.IsNullOrWhiteSpace(providerInstance)
            && TryParseHost(FindConfiguration(configured, providerInstance)?.Host, out var authority)
                ? authority
                : null;

    /// <summary>
    /// Returns the other canonical key for a canonical Copilot key (<c>copilot</c> and
    /// <c>github-copilot</c> name the same instance), or an empty list for any other key.
    /// </summary>
    /// <param name="providerInstance">The instance key.</param>
    public static IReadOnlyList<string> EquivalentKeys(string? providerInstance)
    {
        if (!IsCopilotType(providerInstance))
            return [];

        return [string.Equals(providerInstance, LegacyAlias, StringComparison.OrdinalIgnoreCase) ? Canonical : LegacyAlias];
    }

    /// <summary>
    /// Binds a stored credential to the instance's authority (#4789): the configured host and the
    /// host that issued the credential must both parse and agree. A blank host on either side means
    /// github.com, so legacy installs are unaffected, while a github.com token can never be presented
    /// to a tenant (or the reverse) after the configuration or the auth file is edited by hand.
    /// </summary>
    /// <param name="configuredHost">The instance's configured host, or <c>null</c> for github.com.</param>
    /// <param name="credentialHost">The host recorded with the credential, or <c>null</c> for github.com.</param>
    /// <param name="authority">The bound authority, or github.com when binding fails.</param>
    public static bool TryBindCredentialHost(string? configuredHost, string? credentialHost, out CopilotAuthority authority)
    {
        if (TryParseHost(configuredHost, out var configured)
            && TryParseHost(credentialHost, out var issued)
            && configured == issued)
        {
            authority = configured;
            return true;
        }

        authority = CopilotAuthority.GitHub;
        return false;
    }

    /// <summary>
    /// Parses an optional host: blank means github.com; anything else must be a valid authority.
    /// </summary>
    /// <param name="host">The host to parse.</param>
    /// <param name="authority">The parsed authority, or github.com when parsing fails.</param>
    public static bool TryParseHost(string? host, out CopilotAuthority authority)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            authority = CopilotAuthority.GitHub;
            return true;
        }

        if (CopilotAuthority.TryFrom(host, out authority))
            return true;

        authority = CopilotAuthority.GitHub;
        return false;
    }
}
