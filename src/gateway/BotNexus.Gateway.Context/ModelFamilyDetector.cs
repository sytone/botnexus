using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Context;

/// <summary>
/// Detects the model family from a model identifier string.
/// Used by <see cref="ModelGuidanceSection"/> to select per-family prompt defaults.
/// </summary>
public static class ModelFamilyDetector
{
    /// <summary>Claude family (Anthropic).</summary>
    public const string Claude = "claude";

    /// <summary>GPT family (OpenAI).</summary>
    public const string Gpt = "gpt";

    /// <summary>Gemini family (Google).</summary>
    public const string Gemini = "gemini";

    /// <summary>Copilot family (GitHub).</summary>
    public const string Copilot = "copilot";

    /// <summary>DeepSeek family.</summary>
    public const string DeepSeek = "deepseek";

    /// <summary>Qwen family (Alibaba).</summary>
    public const string Qwen = "qwen";

    /// <summary>Llama family (Meta).</summary>
    public const string Llama = "llama";

    /// <summary>Unknown/unrecognized model family.</summary>
    public const string Unknown = "unknown";

    /// <summary>
    /// Determines the model family from a model identifier, falling back to the family the active
    /// provider exclusively serves when the id alone does not resolve one.
    /// </summary>
    /// <remarks>
    /// Matching the model id alone misses models served under vanity ids that carry no family
    /// substring (#3104) -- those sessions silently lost their family guidance because
    /// <see cref="ModelGuidanceSection"/> drops the whole section on <see cref="Unknown"/>.
    /// The model id is still consulted first and still wins whenever it resolves, so every
    /// existing id-only mapping is unchanged. The provider family is only a fallback, resolved by
    /// <see cref="ProviderModelFamilyHints"/> from the provider packages, which declare it only for
    /// providers that serve exactly one family.
    /// </remarks>
    /// <param name="modelId">The model identifier (e.g. "claude-sonnet-4-20250514", "gpt-4o", "gemini-2.5-pro").</param>
    /// <param name="providerFamily">Optional family the active provider exclusively serves, or null.</param>
    /// <returns>A family name, or <see cref="Unknown"/> if no match.</returns>
    public static string GetModelFamily(string? modelId, string? providerFamily = null)
    {
        // A blank model id identifies no model at all; a known provider must not invent a family
        // for it, or every unconfigured run would inherit that provider's guidance.
        if (string.IsNullOrWhiteSpace(modelId))
            return Unknown;

        var id = modelId.AsSpan();

        if (id.Contains("claude", StringComparison.OrdinalIgnoreCase))
            return Claude;

        // Slash-qualified IDs identify the model after the broker (e.g. copilot/gpt-6).
        // Keep legacy composite names such as github-copilot-gpt-4 classified as before.
        var qualifiedModel = modelId[(modelId.LastIndexOf('/') + 1)..];
        if (id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase) ||
            (qualifiedModel.StartsWith("gpt", StringComparison.OrdinalIgnoreCase) &&
             ModelFamilyVersion.ContainsFamilyToken(qualifiedModel, Gpt)) ||
            id.Contains("o1", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("o3", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("o4", StringComparison.OrdinalIgnoreCase))
            return Gpt;

        if (id.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            return Gemini;

        if (id.Contains("copilot", StringComparison.OrdinalIgnoreCase))
            return Copilot;

        if (id.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
            return DeepSeek;

        if (id.Contains("qwen", StringComparison.OrdinalIgnoreCase))
            return Qwen;

        if (id.Contains("llama", StringComparison.OrdinalIgnoreCase))
            return Llama;

        if (!string.IsNullOrWhiteSpace(providerFamily))
            return providerFamily.Trim();

        return Unknown;
    }
}
