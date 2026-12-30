using BotNexus.Agent.Providers.Core.Streaming;

namespace BotNexus.Agent.Providers.OpenAI;

/// <summary>
/// The OpenAI API rejects tool-call ids longer than 40 characters, so ids carried over from another
/// provider's transcript are shortened before they reach it.
/// </summary>
public sealed class OpenAIToolCallIdLengthLimit : IToolCallIdLengthLimit
{
    private const int MaxToolCallIdLength = 40;

    /// <inheritdoc />
    public int? MaxLengthFor(string targetProviderId)
        => string.Equals(targetProviderId, OpenAIModelCatalog.ProviderKey, StringComparison.OrdinalIgnoreCase)
            ? MaxToolCallIdLength
            : null;
}
