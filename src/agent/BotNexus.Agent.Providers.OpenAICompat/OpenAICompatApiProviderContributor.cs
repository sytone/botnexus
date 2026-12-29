using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.OpenAICompat;

/// <summary>
/// Contributes the OpenAI-compatible chat transport over the host's shared provider HTTP client.
/// </summary>
/// <param name="httpClients">Creates the host's provider HTTP clients.</param>
public sealed class OpenAICompatApiProviderContributor(IProviderHttpClientFactory httpClients) : IApiProviderContributor
{
    /// <inheritdoc />
    public IReadOnlyList<IApiProvider> CreateApiProviders() =>
        [new OpenAICompatProvider(httpClients.CreateClient(IProviderHttpClientFactory.DefaultClientName))];
}
