using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Declares every Copilot instance whose configured authority is not github.com - a GHE.com tenant,
/// or an invalid host that must fail closed - as tenant-bound (#4789). The legacy <c>copilot</c> key
/// and <c>github-copilot</c> are one instance, so both resolve to the canonical key.
/// </summary>
public sealed class CopilotTenantBoundary : IProviderTenantBoundary
{
    /// <inheritdoc />
    public string? ResolveTenantInstance(string providerInstance, IReadOnlyList<ConfiguredProviderInstance> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        if (!CopilotProviderInstances.IsCopilotInstance(configured, providerInstance) ||
            CopilotProviderInstances.ConfiguredAuthority(configured, providerInstance) is { IsGitHubDotCom: true })
        {
            return null;
        }

        return CopilotProviderInstances.IsCopilotType(providerInstance) ? CopilotProviderInstances.Canonical : providerInstance;
    }
}
