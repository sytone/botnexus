using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Answers endpoint and credential questions for catalogue composition only while the live provider
/// configuration still matches the startup revision the catalogue is composed from. The host's
/// endpoint and credential authorities read live configuration, so after a reload that changes an
/// instance (for example from github.com to an enterprise tenant) they would pair the revision's
/// authority with another revision's endpoint or token. A changed instance gets no endpoint override
/// and no credential: its catalogue follows the revision and its discovery is skipped, never mixed.
/// </summary>
/// <remarks>
/// The match is checked both before and after the delegated lookup, so a reload while the authority
/// reads (including across an asynchronous credential refresh) is rejected rather than returned.
/// </remarks>
internal sealed class RevisionBoundProviderPorts : IProviderEndpointResolver, IProviderCredentialSource
{
    private static readonly ProviderCredential NoCredential = new(null, null);

    private readonly ProviderConfigurationRevision _revision;
    private readonly IProviderInstanceSource _live;
    private readonly IProviderEndpointResolver _endpoints;
    private readonly IProviderCredentialSource _credentials;

    public RevisionBoundProviderPorts(
        ProviderConfigurationRevision revision,
        IProviderInstanceSource live,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials)
    {
        _revision = revision;
        _live = live;
        _endpoints = endpoints;
        _credentials = credentials;
    }

    public string? GetApiEndpoint(string providerInstance)
    {
        if (!Unchanged(providerInstance))
            return null;
        var endpoint = _endpoints.GetApiEndpoint(providerInstance);
        return Unchanged(providerInstance) ? endpoint : null;
    }

    public async Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
    {
        if (!Unchanged(providerInstance))
            return null;
        var key = await _credentials.GetApiKeyAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return Unchanged(providerInstance) ? key : null;
    }

    public async Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
    {
        if (!Unchanged(providerInstance))
            return NoCredential;
        var credential = await _credentials.ResolveProviderCredentialAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return Unchanged(providerInstance) ? credential : NoCredential;
    }

    // A key declared in either revision is compared directly. A key declared in neither may still be
    // answered from another declaration (an implicit canonical instance resolved through an alias
    // key), which this neutral port cannot see, so it is unchanged only if no declaration changed.
    private bool Unchanged(string providerInstance)
    {
        var live = _live.GetConfiguredProviderInstances();
        var captured = ConfiguredProviderInstance.Find(_revision.Instances, providerInstance);
        var current = ConfiguredProviderInstance.Find(live, providerInstance);
        return captured is null && current is null
            ? _revision.Instances.SequenceEqual(live)
            : captured == current;
    }
}