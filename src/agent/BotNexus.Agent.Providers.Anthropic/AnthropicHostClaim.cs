using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>Attributes requests to the Anthropic API hosts to the direct Anthropic provider.</summary>
public sealed class AnthropicHostClaim : IProviderHostClaim
{
    private static readonly string[] HostDomains = ["anthropic.com"];

    /// <inheritdoc />
    public string ProviderId => AnthropicModelCatalog.ProviderKey;

    /// <inheritdoc />
    public IReadOnlyList<string> Domains => HostDomains;
}
