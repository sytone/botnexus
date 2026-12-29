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

    private readonly IProviderInstanceSource _instances;
    private readonly IProviderInstanceAuthenticationSource _authentication;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ISecretRedactor? _secretRedactor;

    /// <summary>Creates the contributor over the host's provider-neutral ports.</summary>
    /// <param name="instances">The configured provider instances.</param>
    /// <param name="authentication">The authentication each Foundry instance's operator configured.</param>
    /// <param name="loggerFactory">Creates the provider's logger.</param>
    /// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
    public MicrosoftFoundryApiProviderContributor(
        IProviderInstanceSource instances,
        IProviderInstanceAuthenticationSource authentication,
        ILoggerFactory loggerFactory,
        ISecretRedactor? secretRedactor = null)
    {
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(authentication);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _instances = instances;
        _authentication = authentication;
        _loggerFactory = loggerFactory;
        _secretRedactor = secretRedactor;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">An enabled Foundry instance is misconfigured.</exception>
    public IReadOnlyList<IApiProvider> CreateApiProviders()
    {
        var instances = MicrosoftFoundryInstances.Enabled(_instances.GetConfiguredProviderInstances())
            .Select(instance => new MicrosoftFoundryResponsesInstance(
                instance.Name,
                MicrosoftFoundryInstances.ValidateInferenceEndpoint(instance),
                CreateAuthentication(instance)))
            .ToList();

        return instances.Count == 0
            ? []
            : [new MicrosoftFoundryResponsesProvider(
                instances,
                _loggerFactory.CreateLogger<MicrosoftFoundryResponsesProvider>(),
                _secretRedactor)];
    }

    private MicrosoftFoundryAuthentication CreateAuthentication(ConfiguredProviderInstance instance)
    {
        var authentication = _authentication.GetAuthentication(instance.Name);
        var type = authentication?.Type?.Trim().ToLowerInvariant();
        return type switch
        {
            "entra-default" => MicrosoftFoundryAuthentication.DefaultAzureCredential(),
            "managed-identity" => MicrosoftFoundryAuthentication.SystemAssignedManagedIdentity(),
            "user-assigned-managed-identity" when !string.IsNullOrWhiteSpace(authentication?.ClientId) =>
                MicrosoftFoundryAuthentication.UserAssignedManagedIdentity(authentication.ClientId),
            "user-assigned-managed-identity" => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instance.Name}' requires authentication.clientId for user-assigned managed identity."),
            "api-key" when !string.IsNullOrWhiteSpace(authentication?.ApiKey) => MicrosoftFoundryAuthentication.ApiKey(authentication.ApiKey),
            "api-key" => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instance.Name}' requires apiKey for API-key authentication."),
            _ => throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instance.Name}' has unsupported authentication type '{authentication?.Type}'."),
        };
    }
}
