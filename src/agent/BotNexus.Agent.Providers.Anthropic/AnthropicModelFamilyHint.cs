using BotNexus.Agent.Providers.Core.ModelFamilies;

namespace BotNexus.Agent.Providers.Anthropic;

/// <summary>The Anthropic API serves only Claude models.</summary>
public sealed class AnthropicModelFamilyHint : IProviderModelFamilyHint
{
    /// <inheritdoc />
    public string? FamilyFor(string providerId)
        => string.Equals(providerId, "anthropic", StringComparison.OrdinalIgnoreCase) ? "claude" : null;
}