namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The configured provider instances, their operator-declared chat models and their authentication,
/// all read from one revision of the host's configuration. Hosts register the revision captured at
/// startup as a singleton, so the transports a provider builds and the catalogue composed for them
/// describe the same instances even when the configuration reloads between the two.
/// </summary>
/// <param name="Instances">Every configured provider instance, including disabled ones.</param>
/// <param name="ConfiguredModels">The chat models declared for those instances, from the same revision.</param>
/// <param name="Authentication">The instances' authentication, from the same revision.</param>
/// <param name="Liveness">Whether the live configuration is still this revision.</param>
public sealed record ProviderConfigurationRevision(
    IReadOnlyList<ConfiguredProviderInstance> Instances,
    IConfiguredModelSource ConfiguredModels,
    IProviderInstanceAuthenticationSource Authentication,
    IProviderConfigurationRevisionLiveness Liveness);