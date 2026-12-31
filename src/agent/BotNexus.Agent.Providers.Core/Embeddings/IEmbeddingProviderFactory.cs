namespace BotNexus.Agent.Providers.Core.Embeddings;

/// <summary>
/// Builds an <see cref="IEmbeddingProvider"/> for an operator-configured embeddings endpoint. Hosts
/// discover every implementation and pick the one whose <see cref="Api"/> matches the configured
/// wire protocol, so the host names no provider package when it enables semantic memory.
/// </summary>
/// <remarks>
/// Implementations are activated by the host container and take their dependencies through their
/// constructor.
/// </remarks>
public interface IEmbeddingProviderFactory : IProviderContract
{
    /// <summary>The embeddings wire protocol this factory speaks, for example <c>openai-compat</c>.</summary>
    string Api { get; }

    /// <summary>Creates the provider serving <paramref name="endpoint"/>.</summary>
    /// <param name="endpoint">The configured endpoint, model and credential.</param>
    IEmbeddingProvider Create(EmbeddingEndpoint endpoint);
}
