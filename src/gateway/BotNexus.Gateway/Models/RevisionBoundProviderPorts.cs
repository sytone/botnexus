using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Answers endpoint and credential questions for catalogue composition only while an instance's live
/// configuration still matches the startup revision the catalogue is composed from. The host's
/// endpoint and credential authorities read live configuration, so after a reload that changes an
/// instance (for example from github.com to an enterprise tenant) they would pair the revision's
/// authority with another revision's endpoint or token. A changed instance gets no endpoint override
/// and no credential: its catalogue follows the revision and its discovery is skipped, never mixed.
/// </summary>
internal sealed class RevisionBoundProviderPorts : IProviderEndpointResolver, IProviderCredentialSource
{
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
        => Unchanged(providerInstance) ? _endpoints.GetApiEndpoint(providerInstance) : null;

    public Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
        => Unchanged(providerInstance)
            ? _credentials.GetApiKeyAsync(providerInstance, cancellationToken)
            : Task.FromResult<string?>(null);

    public Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
        => Unchanged(providerInstance)
            ? _credentials.ResolveProviderCredentialAsync(providerInstance, cancellationToken)
            : Task.FromResult(new ProviderCredential(null, null));

    // An instance absent from both the revision and live configuration (an implicit instance) is
    // unchanged; one added, removed or edited since the revision is not.
    private bool Unchanged(string providerInstance)
        => ConfiguredProviderInstance.Find(_revision.Instances, providerInstance)
            == ConfiguredProviderInstance.Find(_live.GetConfiguredProviderInstances(), providerInstance);
}