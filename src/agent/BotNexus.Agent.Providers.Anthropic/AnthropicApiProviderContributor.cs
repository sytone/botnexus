using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.RequestHeaders;
using BotNexus.Gateway.Abstractions.Security;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>
/// Contributes the Anthropic Messages transport over the host's shared provider HTTP client.
/// </summary>
/// <param name="httpClients">Creates the host's provider HTTP clients.</param>
/// <param name="headerContributors">Provider-declared headers the shared transport applies to every request.</param>
/// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
public sealed class AnthropicApiProviderContributor(
    IProviderHttpClientFactory httpClients,
    IEnumerable<IProviderRequestHeaderContributor> headerContributors,
    ISecretRedactor? secretRedactor = null) : IApiProviderContributor
{
    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders() =>
        [new AnthropicProvider(httpClients.CreateClient(IProviderHttpClientFactory.DefaultClientName), secretRedactor, headerContributors)];
}
