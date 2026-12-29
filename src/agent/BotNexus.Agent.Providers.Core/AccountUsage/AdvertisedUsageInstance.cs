namespace BotNexus.Agent.Providers.Core.AccountUsage;

/// <summary>
/// An instance a provider offers in the usage picker. Hosts default to a configured instance before
/// an implicit one, so a provider that always offers its canonical account never takes the default
/// from another provider the operator actually configured.
/// </summary>
/// <param name="Name">The instance key a caller names.</param>
/// <param name="IsConfigured">
/// <c>true</c> when the operator declared the instance; <c>false</c> when the provider offers it
/// implicitly, such as a canonical account that exists without configuration.
/// </param>
public sealed record AdvertisedUsageInstance(string Name, bool IsConfigured);