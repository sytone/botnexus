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
/// Liveness is per instance and monotonic: an instance is current while every key that names it (its
/// canonical key and each alias, any of which an operator may declare it under) is. It is checked after
/// each delegated lookup (including across an asynchronous credential refresh). A reload before or during a lookup, even one a later
/// reload reverts, is therefore rejected; and because an earlier endpoint was returned only while the
/// instance was current, a later credential can never come from a different revision than that endpoint.
/// A reload after an instance's last lookup (for example while its discovery request is in flight) is
/// caught by <see cref="Reconfirm"/>, which the composition calls once the work that used the answers
/// has finished.
/// </remarks>
internal sealed class RevisionBoundProviderPorts : IProviderEndpointResolver, IProviderCredentialSource
{
    private static readonly ProviderCredential NoCredential = new(null, null);

    private readonly IProviderConfigurationRevisionLiveness _revision;
    private readonly Func<string, IReadOnlyList<string>> _keysOf;
    private readonly IProviderEndpointResolver _endpoints;
    private readonly IProviderCredentialSource _credentials;
    private readonly ConcurrentDictionary<string, byte> _queried = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _refused = new(StringComparer.OrdinalIgnoreCase);

    public RevisionBoundProviderPorts(
        IProviderConfigurationRevisionLiveness revision,
        Func<string, IReadOnlyList<string>> keysOf,
        IProviderEndpointResolver endpoints,
        IProviderCredentialSource credentials)
    {
        _revision = revision;
        _keysOf = keysOf;
        _endpoints = endpoints;
        _credentials = credentials;
    }

    /// <summary>The instances a lookup was refused for because their configuration moved on.</summary>
    public IReadOnlyCollection<string> Refused => _refused.Keys.ToList();

    /// <summary>
    /// Rechecks every instance a lookup was answered for, recording in <see cref="Refused"/> any whose
    /// configuration has moved on since, so an answer used after its revision ended is never kept.
    /// </summary>
    public void Reconfirm()
    {
        foreach (var providerInstance in _queried.Keys)
            IsCurrent(providerInstance);
    }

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
        _queried.TryAdd(providerInstance, 0);
        if (_keysOf(providerInstance).All(_revision.IsCurrent))
            return true;
        _refused.TryAdd(providerInstance, 0);
        return false;
    }
}