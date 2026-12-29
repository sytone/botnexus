using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Answers endpoint and credential questions for catalogue composition only while the live provider
/// configuration is still the startup revision the catalogue is composed from. The host's endpoint
/// and credential authorities read live configuration, so after a reload (for example an instance
/// moved from github.com to an enterprise tenant, or another credential selected) they would pair
/// the revision's authority with another revision's endpoint or token. Once the configuration has
/// moved on, every lookup returns no endpoint override and no credential: catalogues follow the
/// revision and discovery is skipped, never mixed.
/// </summary>
/// <remarks>
/// The revision's liveness is monotonic and checked both before and after each delegated lookup
/// (including across an asynchronous credential refresh). A reload during a lookup, even one a later
/// reload reverts, is rejected; and because an earlier endpoint was returned only while the revision
/// was current, a later credential can never come from a different revision than that endpoint.
/// </remarks>
internal sealed class RevisionBoundProviderPorts : IProviderEndpointResolver, IProviderCredentialSource
{
    private static readonly ProviderCredential NoCredential = new(null, null);

    private readonly IProviderConfigurationRevisionLiveness _revision;
    private readonly IProviderEndpointResolver _endpoints;
    private readonly IProviderCredentialSource _credentials;

    public RevisionBoundProviderPorts(
        IProviderConfigurationRevisionLiveness revision,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials)
    {
        _revision = revision;
        _endpoints = endpoints;
        _credentials = credentials;
    }

    public string? GetApiEndpoint(string providerInstance)
    {
        if (!_revision.IsCurrent)
            return null;
        var endpoint = _endpoints.GetApiEndpoint(providerInstance);
        return _revision.IsCurrent ? endpoint : null;
    }

    public async Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
    {
        if (!_revision.IsCurrent)
            return null;
        var key = await _credentials.GetApiKeyAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return _revision.IsCurrent ? key : null;
    }

    public async Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
    {
        if (!_revision.IsCurrent)
            return NoCredential;
        var credential = await _credentials.ResolveProviderCredentialAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return _revision.IsCurrent ? credential : NoCredential;
    }
}