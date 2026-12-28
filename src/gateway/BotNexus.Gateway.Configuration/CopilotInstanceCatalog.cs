using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Registers every configured GitHub Copilot instance's built-in catalogue and builds its live
/// discovery overlay, bound to the instance's authentication authority (#4789).
/// </summary>
/// <remarks>
/// A github.com instance keeps the public built-in catalogue as its fallback when discovery fails.
/// A GHE.com instance gets no built-ins: the public catalogue says nothing about what that tenant
/// is entitled to, so a failed discovery must leave the instance without models rather than
/// advertising public ones as confirmed. Its discovery provider only trusts the tenant's endpoints.
/// </remarks>
public static class CopilotInstanceCatalog
{
    /// <summary>
    /// Registers built-ins for github.com-bound instances and returns one discovery provider per
    /// configured Copilot instance. The canonical <c>github-copilot</c> instance is always included;
    /// further enabled instances of type <c>github-copilot</c> are added by name.
    /// </summary>
    /// <param name="models">The model registry to populate.</param>
    /// <param name="builtInModels">The built-in catalogue source.</param>
    /// <param name="platformConfig">The platform configuration naming the instances.</param>
    /// <param name="authManager">Resolves each instance's credentials, endpoint and authority.</param>
    /// <param name="discoveryClient">The discovery transport shared by all instances.</param>
    /// <param name="loggerFactory">Creates per-provider loggers.</param>
    public static IReadOnlyList<IModelDiscoveryProvider> Register(
        ModelRegistry models,
        BuiltInModels builtInModels,
        PlatformConfig platformConfig,
        GatewayAuthManager authManager,
        CopilotDiscoveryClient discoveryClient,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(builtInModels);
        ArgumentNullException.ThrowIfNull(platformConfig);
        ArgumentNullException.ThrowIfNull(authManager);
        ArgumentNullException.ThrowIfNull(discoveryClient);
        ArgumentNullException.ThrowIfNull(loggerFactory);

        var instances = new List<string> { "github-copilot" };
        if (platformConfig.Providers is not null)
        {
            foreach (var (providerName, providerConfig) in platformConfig.Providers)
            {
                if (providerConfig.Enabled &&
                    string.Equals(providerConfig.Type, "github-copilot", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(providerName, "github-copilot", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(providerName, "copilot", StringComparison.OrdinalIgnoreCase) &&
                    !instances.Contains(providerName, StringComparer.OrdinalIgnoreCase))
                {
                    instances.Add(providerName);
                }
            }
        }

        var discoveries = new List<IModelDiscoveryProvider>(instances.Count);
        foreach (var instance in instances)
        {
            var authority = authManager.GetConfiguredCopilotAuthority(instance);
            if (authority is { IsGitHubDotCom: true })
                builtInModels.RegisterCopilotInstance(models, instance, authManager.GetApiEndpoint);

            var providerInstance = instance;
            discoveries.Add(new CopilotModelDiscoveryProvider(
                discoveryClient,
                async ct =>
                {
                    var apiKey = await authManager.GetApiKeyAsync(providerInstance, ct).ConfigureAwait(false);
                    var endpoint = authManager.GetApiEndpoint(providerInstance);
                    return (apiKey, endpoint);
                },
                loggerFactory.CreateLogger<CopilotModelDiscoveryProvider>(),
                providerInstance,
                authority is { IsGitHubDotCom: false } enterprise ? enterprise : null));
        }

        return discoveries;
    }
}
