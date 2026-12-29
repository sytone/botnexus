namespace BotNexus.Agent.Providers.Core.Embeddings;

/// <summary>
/// One operator-configured embeddings endpoint, in the provider-neutral shape an
/// <see cref="IEmbeddingProviderFactory"/> consumes. A class rather than a record so the API key is
/// never printed by a generated <c>ToString</c>.
/// </summary>
public sealed class EmbeddingEndpoint
{
    /// <summary>Creates an endpoint description.</summary>
    /// <param name="providerKey">The registry key memory looks the provider up by.</param>
    /// <param name="baseUrl">The endpoint base URL.</param>
    /// <param name="model">The embedding model id.</param>
    /// <param name="dimensions">The vector width the model produces.</param>
    /// <param name="apiKey">The credential, or <c>null</c> for an unauthenticated endpoint.</param>
    public EmbeddingEndpoint(string providerKey, string baseUrl, string model, int dimensions, string? apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ProviderKey = providerKey;
        BaseUrl = baseUrl;
        Model = model;
        Dimensions = dimensions;
        ApiKey = apiKey;
    }

    /// <summary>The registry key memory looks the provider up by.</summary>
    public string ProviderKey { get; }

    /// <summary>The endpoint base URL.</summary>
    public string BaseUrl { get; }

    /// <summary>The embedding model id.</summary>
    public string Model { get; }

    /// <summary>The vector width the model produces.</summary>
    public int Dimensions { get; }

    /// <summary>The credential, or <c>null</c> for an unauthenticated endpoint.</summary>
    public string? ApiKey { get; }

    /// <inheritdoc />
    public override string ToString() => $"{ProviderKey} ({Model} at {BaseUrl})";
}
