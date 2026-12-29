using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Providers.Conformance.Tests;

/// <summary>
/// A test host that implements every port a provider contract reads (#5286): the configured
/// instances, endpoint overrides and credentials. Each answer defaults to "nothing configured", so a
/// test supplies only what its scenario needs.
/// </summary>
public sealed class FakeProviderHost : IProviderInstanceSource, IProviderEndpointResolver, IProviderCredentialSource
{
    /// <summary>A host with no instances, no endpoint overrides and no credentials.</summary>
    public static FakeProviderHost Empty { get; } = new();

    /// <summary>The configured provider instances returned by <see cref="GetConfiguredProviderInstances"/>.</summary>
    public IReadOnlyList<ConfiguredProviderInstance> Instances { get; init; } = [];

    /// <summary>Maps a provider instance to its endpoint override, or <c>null</c> for none.</summary>
    public Func<string, string?> Endpoint { get; init; } = _ => null;

    /// <summary>Maps a provider instance to its API key, or <c>null</c> for none.</summary>
    public Func<string, string?> ApiKey { get; init; } = _ => null;

    /// <summary>
    /// Maps a provider instance to its credential with issuer; defaults to <see cref="ApiKey"/> with
    /// no recorded issuer.
    /// </summary>
    public Func<string, ProviderCredential>? Credential { get; init; }

    /// <inheritdoc />
    public IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances() => Instances;

    /// <inheritdoc />
    public string? GetApiEndpoint(string providerInstance) => Endpoint(providerInstance);

    /// <inheritdoc />
    public Task<string?> GetApiKeyAsync(string providerInstance, CancellationToken cancellationToken)
        => Task.FromResult(ApiKey(providerInstance));

    /// <inheritdoc />
    public Task<ProviderCredential> ResolveProviderCredentialAsync(string providerInstance, CancellationToken cancellationToken)
        => Task.FromResult(Credential?.Invoke(providerInstance) ?? new ProviderCredential(ApiKey(providerInstance), null));
}
