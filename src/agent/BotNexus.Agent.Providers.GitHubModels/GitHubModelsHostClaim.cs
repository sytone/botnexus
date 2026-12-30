using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Agent.Providers.GitHubModels;

/// <summary>
/// Attributes requests to the GitHub Models hosts, current and legacy Azure inference, to the
/// GitHub Models provider.
/// </summary>
public sealed class GitHubModelsHostClaim : IProviderHostClaim
{
    private static readonly string[] HostDomains = ["models.github.ai", "inference.ai.azure.com"];

    /// <inheritdoc />
    public string ProviderId => GitHubModelsProvider.ProviderName;

    /// <inheritdoc />
    public IReadOnlyList<string> Domains => HostDomains;
}
