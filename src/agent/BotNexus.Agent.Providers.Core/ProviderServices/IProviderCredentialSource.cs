namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Resolves the current credential for a provider instance. Providers ask through this port rather
/// than reading auth stores or environment variables, so credential policy (refresh, fall-through,
/// authority binding) lives in one host-owned place and applies to every provider alike.
/// </summary>
public interface IProviderCredentialSource
{
    /// <summary>
    /// Returns the API key for <paramref name="providerInstance"/>, or <c>null</c> when none is
    /// available. Follows the host's inference fall-through rules, so it is what a model call or a
    /// discovery request would send.
    /// </summary>
    /// <param name="providerInstance">The provider-instance key.</param>
    /// <param name="cancellationToken">Cancels credential resolution, including any refresh.</param>
    Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the credential for <paramref name="providerInstance"/> together with the authority that
    /// issued it, taken from one snapshot. A caller that binds a token to an endpoint uses the issuer
    /// to refuse a token issued by a different authority than the endpoint trusts.
    /// </summary>
    /// <param name="providerInstance">The provider-instance key.</param>
    /// <param name="cancellationToken">Cancels credential resolution, including any refresh.</param>
    Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken);
}
