using BotNexus.Agent.Providers.Core.ModelFamilies;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>The OpenAI and Azure OpenAI Responses instances serve only GPT-family models.</summary>
public sealed class OpenAIModelFamilyHint : IProviderModelFamilyHint
{
    /// <inheritdoc />
    public string? FamilyFor(string providerId)
        => string.Equals(providerId, "openai", StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, "azure-openai-responses", StringComparison.OrdinalIgnoreCase)
            ? "gpt"
            : null;
}