using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// Attributes requests to the OpenAI API hosts to the direct OpenAI provider. OpenAI reports the
/// conventional <c>x-ratelimit-*</c> headers, so it declares no dialect of its own.
/// </summary>
public sealed class OpenAIHostClaim : IProviderHostClaim
{
    private static readonly string[] HostDomains = ["openai.com"];

    /// <inheritdoc />
    public string ProviderId => OpenAIModelCatalog.ProviderKey;

    /// <inheritdoc />
    public IReadOnlyList<string> Domains => HostDomains;
}
