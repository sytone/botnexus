using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Embeddings;
using BotNexus.Gateway.Abstractions.Security;

namespace BotNexus.Agent.Providers.OpenAICompat;

/// <summary>
/// Builds embeddings providers for endpoints that speak the OpenAI-compatible embeddings protocol,
/// which is what an operator's semantic-memory configuration targets (#2855).
/// </summary>
/// <param name="httpClients">Creates the host's provider HTTP clients.</param>
/// <param name="secretRedactor">Scrubs credentials from provider error text, when the host has one.</param>
public sealed class OpenAICompatEmbeddingProviderFactory(
    IProviderHttpClientFactory httpClients,
    ISecretRedactor? secretRedactor = null) : IEmbeddingProviderFactory
{
    /// <summary>The embeddings wire protocol this factory speaks.</summary>
    public const string ApiName = "openai-compat";

    /// <inheritdoc />
    public string Api => ApiName;

    /// <inheritdoc />
    public IEmbeddingProvider Create(EmbeddingEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return new OpenAICompatEmbeddingProvider(
            httpClients.CreateClient(IProviderHttpClientFactory.DefaultClientName),
            endpoint.ProviderKey,
            endpoint.BaseUrl,
            [new EmbeddingModelDescriptor(endpoint.Model, endpoint.Dimensions)],
            endpoint.ApiKey,
            secretRedactor);
    }
}
