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
    /// <summary>The canonical Copilot instance key, always present whether or not it is configured.</summary>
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
    /// and case-insensitive duplicates.
    /// </summary>
    /// <param name="configured">Every configured provider instance, in configuration order.</param>
    public static IReadOnlyList<string> Enumerate(IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        var instances = new List<string> { Canonical };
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
    /// keys only, the other canonical key. Returns <c>null</c> when nothing is configured.
    /// </summary>
    /// <param name="configured">Every configured provider instance.</param>
    /// <param name="providerInstance">The instance key.</param>
    public static ConfiguredProviderInstance? FindConfiguration(
        IReadOnlyList<ConfiguredProviderInstance> configured,
        string providerInstance)
    {
        var match = ConfiguredProviderInstance.Find(configured, providerInstance);
        if (match is null && IsCopilotType(providerInstance))
        {
            var alias = string.Equals(providerInstance, LegacyAlias, StringComparison.OrdinalIgnoreCase) ? Canonical : LegacyAlias;
            match = ConfiguredProviderInstance.Find(configured, alias);
        }

        return match;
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
