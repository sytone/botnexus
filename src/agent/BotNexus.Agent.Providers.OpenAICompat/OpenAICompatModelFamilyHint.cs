using BotNexus.Agent.Providers.Core.ModelFamilies;

namespace BotNexus.Agent.Providers.OpenAICompat;

/// <summary>
/// OpenAI-compatible instances named after a single-vendor endpoint serve only that vendor's models:
/// <c>google</c> (the Gemini OpenAI-compatible API) and <c>deepseek</c>, which
/// <see cref="CompatDetector"/> also recognises by instance id.
/// </summary>
public sealed class OpenAICompatModelFamilyHint : IProviderModelFamilyHint
{
    /// <inheritdoc />
    public string? FamilyFor(string providerId)
    {
        if (string.Equals(providerId, "google", StringComparison.OrdinalIgnoreCase))
            return "gemini";
        return string.Equals(providerId, "deepseek", StringComparison.OrdinalIgnoreCase) ? "deepseek" : null;
    }
}