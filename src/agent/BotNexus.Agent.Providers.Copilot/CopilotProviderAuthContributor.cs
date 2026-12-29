using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Authentication;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Supplies the GitHub Copilot authentication rules to the host: the <c>copilot</c> and
/// <c>github-copilot</c> keys name one instance, every credential is bound to the GitHub authority
/// its instance is configured for (#4789), and calls are attributed to the signed-in account.
/// </summary>
public sealed class CopilotProviderAuthContributor : IProviderAuthContributor
{
    private static readonly IReadOnlyDictionary<string, object> Unbound =
        new Dictionary<string, object> { [CopilotHeaderScope.MetadataKey] = CopilotHeaderAttribution.Unavailable };

    private readonly CopilotCredentialRefresher _refresher;

    /// <summary>Creates the contributor with the real GitHub Copilot token exchange.</summary>
    public CopilotProviderAuthContributor()
        : this(new CopilotCredentialRefresher())
    {
    }

    /// <summary>Creates the contributor over an explicit refresher, so tests can drive the exchange.</summary>
    /// <param name="refresher">The credential refresher.</param>
    public CopilotProviderAuthContributor(CopilotCredentialRefresher refresher)
    {
        ArgumentNullException.ThrowIfNull(refresher);
        _refresher = refresher;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every call is explicitly unattributed until the owning policy proves which account supplied its
    /// credential, so caller-supplied attribution never outlives the credential it described.
    /// </remarks>
    public IReadOnlyDictionary<string, object> UnboundExecutionMetadata => Unbound;

    /// <inheritdoc />
    public IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey)
        => CopilotProviderInstances.EquivalentKeys(instanceKey);

    /// <inheritdoc />
    public IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return CopilotProviderInstances.IsCopilotType(instance.ProviderType)
            ? new CopilotProviderAuthPolicy(instance, _refresher)
            : null;
    }
}
