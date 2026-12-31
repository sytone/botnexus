using BotNexus.Agent.Providers.Core.ModelFamilies;
using Microsoft.Extensions.Logging;

namespace BotNexus.Gateway.Context;

/// <summary>
/// Resolves a provider instance id to the model family it exclusively serves by asking every
/// provider-declared <see cref="IProviderModelFamilyHint"/>, so prompt building never names a
/// provider. The result feeds <see cref="ModelFamilyDetector.GetModelFamily"/> as its fallback.
/// </summary>
/// <remarks>
/// Every hint is consulted, so registration order never decides the family. Hints that name
/// different families for one id prove nothing about it, so the id gets no family and a warning
/// is logged; the model id or the default guidance then applies.
/// </remarks>
public sealed class ProviderModelFamilyHints
{
    private readonly IProviderModelFamilyHint[] _hints;
    private readonly ILogger<ProviderModelFamilyHints> _logger;

    /// <summary>Creates the resolver over the provider-declared hints registered in DI.</summary>
    /// <param name="hints">Every registered hint; order is irrelevant.</param>
    /// <param name="logger">Reports hints that disagree about a provider id's family.</param>
    public ProviderModelFamilyHints(IEnumerable<IProviderModelFamilyHint> hints, ILogger<ProviderModelFamilyHints> logger)
    {
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(logger);
        _hints = [.. hints];
        _logger = logger;
    }

    /// <summary>
    /// Returns the family <paramref name="providerId"/> exclusively serves, or <c>null</c> when the
    /// id is blank, no provider package claims it, or the claiming packages disagree.
    /// </summary>
    /// <param name="providerId">The active provider instance id.</param>
    public string? For(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return null;

        var trimmed = providerId.Trim();
        string? resolved = null;
        foreach (var hint in _hints)
        {
            if (hint.FamilyFor(trimmed) is not { Length: > 0 } family)
                continue;

            if (resolved is null)
            {
                resolved = family;
            }
            else if (!string.Equals(resolved, family, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Provider model family hints disagree for provider '{ProviderId}' ('{Family}' and '{OtherFamily}'); no family fallback is applied.",
                    trimmed, resolved, family);
                return null;
            }
        }

        return resolved;
    }
}