using BotNexus.Agent.Providers.Core.RateLimits;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>Attributes requests to the GitHub Copilot API hosts to the canonical Copilot provider.</summary>
public sealed class CopilotHostClaim : IProviderHostClaim
{
    private static readonly string[] HostDomains = ["githubcopilot.com"];

    /// <inheritdoc />
    public string ProviderId => CopilotProviderInstances.Canonical;

    /// <inheritdoc />
    public IReadOnlyList<string> Domains => HostDomains;
}
