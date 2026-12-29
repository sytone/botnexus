using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.MicrosoftFoundry;

/// <summary>
/// Which configured instances Microsoft Foundry owns and the one endpoint shape it accepts, shared by
/// the transport and catalogue contributors so both refuse the same misconfiguration with the same
/// message.
/// </summary>
internal static class MicrosoftFoundryInstances
{
    /// <summary>The enabled instances that declare the Foundry provider type, in configuration order.</summary>
    public static IEnumerable<ConfiguredProviderInstance> Enabled(IEnumerable<ConfiguredProviderInstance> instances) =>
        instances.Where(IsEnabled);

    /// <summary>Whether the instance is enabled and declares the Foundry provider type.</summary>
    public static bool IsEnabled(ConfiguredProviderInstance instance) =>
        instance.Enabled
        && string.Equals(instance.Type, MicrosoftFoundryApiProviderContributor.ProviderType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the instance's inference endpoint, refusing any chat API other than Foundry Responses
    /// and any endpoint that is not a plain HTTPS <c>/openai/v1</c> URL.
    /// </summary>
    /// <exception cref="InvalidOperationException">The instance is misconfigured; the message names it.</exception>
    public static Uri ValidateInferenceEndpoint(ConfiguredProviderInstance instance)
    {
        if (!string.Equals(instance.ChatApi, MicrosoftFoundryApiProviderContributor.ProviderApi, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instance.Name}' must use chat API '{MicrosoftFoundryApiProviderContributor.ProviderApi}'.");
        if (!Uri.TryCreate(instance.BaseUrl, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps ||
            !endpoint.IsDefaultPort ||
            endpoint.UserInfo.Length > 0 ||
            endpoint.Query.Length > 0 ||
            endpoint.Fragment.Length > 0 ||
            !string.Equals(endpoint.AbsolutePath.TrimEnd('/'), "/openai/v1", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Microsoft Foundry provider '{instance.Name}' requires an HTTPS inference endpoint ending in /openai/v1.");
        }

        return endpoint;
    }
}
