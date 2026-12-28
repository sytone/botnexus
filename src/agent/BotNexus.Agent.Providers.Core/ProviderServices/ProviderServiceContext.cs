using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Provider-neutral inputs an <see cref="IProviderServiceContributor"/> needs to bind a service.
/// Every member reads the host's CURRENT state when invoked, so a credential function captured in a
/// binding sees configuration and sign-in changes made after the binding was created.
/// </summary>
/// <param name="GetConfiguredInstances">Returns every configured provider instance, in configuration order.</param>
/// <param name="ResolveEndpoint">Resolves the effective API endpoint override for a provider-instance key, or <c>null</c>.</param>
/// <param name="ResolveCredentialAsync">Resolves the current credential for a provider-instance key with its issuer.</param>
public sealed record ProviderServiceContext(
    Func<IReadOnlyList<ConfiguredProviderInstance>> GetConfiguredInstances,
    Func<string, string?> ResolveEndpoint,
    Func<string, CancellationToken, Task<ProviderCredential>> ResolveCredentialAsync);
