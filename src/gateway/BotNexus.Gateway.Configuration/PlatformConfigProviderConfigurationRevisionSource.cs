using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Serves <see cref="IProviderConfigurationRevisionSource"/> from the live platform configuration, so
/// a provider package reads its instances, the models the operator declared for them and their
/// authentication without referencing gateway configuration types, all from the same revision.
/// </summary>
/// <remarks>
/// Each revision is one <see cref="PlatformConfigSnapshot"/>, and its liveness is the snapshot's
/// currency scoped to the asked provider instance, so a reload that rewrites identical values never
/// invalidates a captured revision and an edit to one instance never invalidates another's.
/// </remarks>
public sealed class PlatformConfigProviderConfigurationRevisionSource : IProviderConfigurationRevisionSource, IDisposable
{
    private readonly PlatformConfigSnapshotSource _snapshots;

    /// <summary>
    /// Creates a source that reads the live platform configuration once per capture and observes its
    /// reloads, so a captured revision can tell when the live configuration has moved on.
    /// </summary>
    /// <param name="platformConfig">The platform configuration monitor.</param>
    public PlatformConfigProviderConfigurationRevisionSource(IOptionsMonitor<PlatformConfig> platformConfig)
    {
        ArgumentNullException.ThrowIfNull(platformConfig);
        // Owns its snapshot source until the provider host registers a shared one (#5308).
        _snapshots = new PlatformConfigSnapshotSource(platformConfig);
    }

    /// <summary>Stops observing configuration reloads.</summary>
    public void Dispose() => _snapshots.Dispose();

    /// <inheritdoc />
    /// <remarks>Includes disabled instances; each provider decides what a disabled instance means.</remarks>
    public ProviderConfigurationRevision Capture()
    {
        var snapshot = _snapshots.Current;
        var config = snapshot.Config;
        IReadOnlyList<ConfiguredProviderInstance> instances = config.Providers is { Count: > 0 } providers
            ? providers.Select(PlatformConfigProviderProjection.ToInstance).ToList()
            : [];
        return new ProviderConfigurationRevision(
            instances,
            new DeclaredModels(config),
            new DeclaredAuthentication(config),
            new Liveness(_snapshots, snapshot));
    }

    // A declared name is current while its own declaration is unchanged, and an undeclared name while
    // it stays undeclared. Whatever else backs a name (an alias declaration) is asked about under its
    // own name by the caller, which knows the aliases.
    private sealed class Liveness(IPlatformConfigSnapshotSource snapshots, PlatformConfigSnapshot snapshot)
        : IProviderConfigurationRevisionLiveness
    {
        public bool IsCurrent(string providerInstance)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerInstance);
            return snapshots.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance(providerInstance));
        }
    }

    // Bound to the captured configuration, never the monitor, so every model lookup sees the
    // revision the instances came from.
    private sealed class DeclaredModels(PlatformConfig config) : IConfiguredModelSource
    {
        public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
            return PlatformConfigProviderLookup.Find(config, instanceName) is { } declaration
                ? ConfiguredChatModelProjection.Project(config, declaration.Key, declaration.Value, declaration.Value.ResolveChatApi() ?? string.Empty)
                : [];
        }
    }

    // The API key is projected only with an authentication block: it is part of that block's contract
    // (api-key authentication), not a second copy of the credential the host resolves for every other
    // instance.
    private sealed class DeclaredAuthentication(PlatformConfig config) : IProviderInstanceAuthenticationSource
    {
        public IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerType);
            if (config.Providers is not { Count: > 0 } providers)
                return [];

            return providers
                .Where(declaration => string.Equals(declaration.Value.Type, providerType, StringComparison.OrdinalIgnoreCase))
                .Select(declaration => new AuthenticatedProviderInstance(
                    PlatformConfigProviderProjection.ToInstance(declaration),
                    declaration.Value.Authentication is { } authentication
                        ? new ConfiguredProviderAuthentication(authentication.Type, authentication.ClientId, declaration.Value.ApiKey)
                        : null))
                .ToList();
        }
    }
}