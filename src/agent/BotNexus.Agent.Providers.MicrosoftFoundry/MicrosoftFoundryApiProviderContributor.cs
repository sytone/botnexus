using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Security;
using Microsoft.Extensions.Logging;

namespace BotNexus.Agent.Providers.MicrosoftFoundry;

/// <summary>
/// Serves every enabled Microsoft Foundry instance the operator configured through one
/// <see cref="MicrosoftFoundryResponsesProvider"/>. Configuration that the provider cannot honour
/// fails composition with a message naming the instance, so a misconfigured endpoint or credential is
/// reported at startup rather than on the first conversation.
/// </summary>
/// <remarks>
/// This contributor owns the transport; <see cref="MicrosoftFoundryModelCatalogContributor"/> registers
/// the instance deployments.
/// </remarks>
public sealed class MicrosoftFoundryApiProviderContributor : IApiProviderContributor
{
    /// <summary>The provider type operators declare for a Foundry instance.</summary>
    public const string ProviderType = "microsoft-foundry";

    /// <summary>The single chat API kind a Foundry instance serves.</summary>
    public const string ProviderApi = "microsoft-foundry-responses";

    private readonly ProviderConfigurationRevision _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ISecretRedactor? _secretRedactor;

    /// <summary>Creates the contributor over the host's provider-neutral ports.</summary>
    /// <param name="configuration">
    /// The startup configuration revision; the catalogue registers the Foundry deployments from the same
    /// revision, so every deployment's BaseUrl is an endpoint this transport serves.
    /// </param>
    /// <param name="loggerFactory">Creates the provider's logger.</param>
    /// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
    public MicrosoftFoundryApiProviderContributor(
        ProviderConfigurationRevision configuration,
        ILoggerFactory loggerFactory,
        ISecretRedactor? secretRedactor = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _secretRedactor = secretRedactor;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">An enabled Foundry instance is misconfigured.</exception>
    public IReadOnlyList<IApiProvider> CreateApiProviders()
    {
        // Endpoint and credential come from one configuration revision, so a reload during composition can
        // never send one revision's key to another revision's endpoint.
        var instances = _configuration.Authentication.GetAuthenticatedInstances(ProviderType)
            .Where(c => MicrosoftFoundryInstances.IsEnabled(c.Instance))
            .Select(c => new MicrosoftFoundryResponsesInstance(
                c.Instance.Name,
                MicrosoftFoundryInstances.ValidateInferenceEndpoint(c.Instance),
                CreateAuthentication(c.Instance.Name, c.Authentication)))
            .ToList();

        return instances.Count == 0
            ? []
            : [new MicrosoftFoundryResponsesProvider(
                instances,
                _loggerFactory.CreateLogger<MicrosoftFoundryResponsesProvider>(),
                _secretRedactor)];
    }

    private static MicrosoftFoundryAuthentication CreateAuthentication(string instanceName, ConfiguredProviderAuthentication? authentication)
    {
        var type = authentication?.Type?.Trim().ToLowerInvariant();
        return type switch
        {
            "entra-default" => MicrosoftFoundryAuthentication.DefaultAzureCredential(),
            "managed-identity" => MicrosoftFoundryAuthentication.SystemAssignedManagedIdentity(),
            "user-assigned-managed-identity" when !string.IsNullOrWhiteSpace(authentication?.ClientId) =>
                MicrosoftFoundryAuthentication.UserAssignedManagedIdentity(authentication.ClientId),
            "user-assigned-managed-identity" => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instanceName}' requires authentication.clientId for user-assigned managed identity."),
            "api-key" when !string.IsNullOrWhiteSpace(authentication?.ApiKey) => MicrosoftFoundryAuthentication.ApiKey(authentication.ApiKey),
            "api-key" => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instanceName}' requires apiKey for API-key authentication."),
            _ => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instanceName}' has unsupported authentication type '{authentication?.Type}'."),
        };
    }
}
