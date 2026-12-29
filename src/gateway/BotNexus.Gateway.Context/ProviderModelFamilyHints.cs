using BotNexus.Agent.Providers.Core.ModelFamilies;

namespace BotNexus.Gateway.Context;

/// <summary>
/// Resolves a provider instance id to the model family it exclusively serves by asking every
/// provider-declared <see cref="IProviderModelFamilyHint"/>, so prompt building never names a
/// provider. The result feeds <see cref="ModelFamilyDetector.GetModelFamily"/> as its fallback.
/// </summary>
public sealed class ProviderModelFamilyHints
{
    private readonly IProviderModelFamilyHint[] _hints;

    /// <summary>Creates the resolver over the provider-declared hints registered in DI.</summary>
    /// <param name="hints">Every registered hint; order is irrelevant because hints own disjoint ids.</param>
    public ProviderModelFamilyHints(IEnumerable<IProviderModelFamilyHint> hints)
    {
        ArgumentNullException.ThrowIfNull(hints);
        _hints = [.. hints];
    }

    /// <summary>
    /// Returns the family <paramref name="providerId"/> exclusively serves, or <c>null</c> when the
    /// id is blank or no provider package claims it.
    /// </summary>
    /// <param name="providerId">The active provider instance id.</param>
    public string? For(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return null;

        var trimmed = providerId.Trim();
        foreach (var hint in _hints)
        {
            if (hint.FamilyFor(trimmed) is { Length: > 0 } family)
                return family;
        }

        return null;
    }
}