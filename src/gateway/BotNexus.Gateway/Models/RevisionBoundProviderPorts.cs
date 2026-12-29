using System.Collections.Concurrent;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Models;

/// <summary>
/// Answers endpoint and credential questions for catalogue composition only while the live provider
/// configuration still resolves the asked instance as the revision the catalogue is composed from.
/// The host's endpoint and credential authorities read live configuration, so after a reload (for
/// example an instance moved from github.com to an enterprise tenant, or another credential selected)
/// they would pair the revision's authority with another revision's endpoint or token. A lookup for an
/// instance whose configuration has moved on returns no endpoint override and no credential, never a
/// mix, and the instance is recorded in <see cref="Refused"/> so the composition can recompose it from
/// the newer revision.
/// </summary>
/// <remarks>
/// Liveness is per instance and monotonic, and it is checked after each delegated lookup (including
/// across an asynchronous credential refresh). A reload before or during a lookup, even one a later
/// reload reverts, is therefore rejected; and because an earlier endpoint was returned only while the
/// instance was current, a later credential can never come from a different revision than that endpoint.
/// </remarks>
internal sealed class RevisionBoundProviderPorts : IProviderEndpointResolver, IProviderCredentialSource
{
    private static readonly ProviderCredential NoCredential = new(null, null);

    private readonly IProviderConfigurationRevisionLiveness _revision;
    private readonly IProviderEndpointResolver _endpoints;
    private readonly IProviderCredentialSource _credentials;
    private readonly ConcurrentDictionary<string, byte> _refused = new(StringComparer.OrdinalIgnoreCase);

    public RevisionBoundProviderPorts(
        IProviderConfigurationRevisionLiveness revision,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials)
    {
        _revision = revision;
        _endpoints = endpoints;
        _credentials = credentials;
    }

    /// <summary>The instances a lookup was refused for because their configuration moved on.</summary>
    public IReadOnlyCollection<string> Refused => _refused.Keys.ToList();

    public string? GetApiEndpoint(string providerInstance)
    {
        var endpoint = _endpoints.GetApiEndpoint(providerInstance);
        return IsCurrent(providerInstance) ? endpoint : null;
    }

    public async Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
    {
        var key = await _credentials.GetApiKeyAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return IsCurrent(providerInstance) ? key : null;
    }

    public async Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
    {
        var credential = await _credentials.ResolveProviderCredentialAsync(providerInstance, cancellationToken).ConfigureAwait(false);
        return IsCurrent(providerInstance) ? credential : NoCredential;
    }

    private bool IsCurrent(string providerInstance)
    {
        if (_revision.IsCurrent(providerInstance))
            return true;
        _refused.TryAdd(providerInstance, 0);
        return false;
    }
}