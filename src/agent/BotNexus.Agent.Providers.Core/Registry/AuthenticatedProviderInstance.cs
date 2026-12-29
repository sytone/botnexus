namespace BotNexus.Agent.Providers.Core.Registry;

/// <summary>
/// A configured provider instance together with the authentication configured for it, read from the same
/// configuration revision by <see cref="IProviderInstanceAuthenticationSource"/>.
/// </summary>
/// <param name="Instance">The instance's provider-neutral configuration.</param>
/// <param name="Authentication">
/// The instance's authentication block, or <c>null</c> when the operator wrote none and the instance relies
/// on the host's credential resolution.
/// </param>
public sealed record AuthenticatedProviderInstance(
    ConfiguredProviderInstance Instance,
    ConfiguredProviderAuthentication? Authentication);