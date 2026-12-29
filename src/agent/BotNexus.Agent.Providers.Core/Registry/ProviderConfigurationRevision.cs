namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// The configured provider instances and their operator-declared chat models, both read from one
/// revision of the host's configuration. Catalogue composition reads them together so a reload that
/// lands mid-composition cannot pair one revision's instances with another revision's models.
/// </summary>
/// <param name="Instances">Every configured provider instance, including disabled ones.</param>
/// <param name="ConfiguredModels">The chat models declared for those instances, from the same revision.</param>
public sealed record ProviderConfigurationRevision(
    IReadOnlyList<ConfiguredProviderInstance> Instances,
    IConfiguredModelSource ConfiguredModels);