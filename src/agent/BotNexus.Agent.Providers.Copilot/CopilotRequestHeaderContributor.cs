using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.RequestHeaders;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// Adds the Copilot dynamic headers (<c>X-Initiator</c>, <c>Openai-Intent</c> and, for image input,
/// <c>Copilot-Vision-Request</c>) when a canonical <c>github-copilot</c> model is sent through a shared
/// OpenAI or Anthropic wire transport rather than one of the Copilot transports.
/// </summary>
public sealed class CopilotRequestHeaderContributor : IProviderRequestHeaderContributor
{
    /// <inheritdoc />
    public void Contribute(HttpRequestMessage request, LlmModel model, IReadOnlyList<Message> messages)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(model);
        if (!string.Equals(model.Provider, CopilotProviderInstances.Canonical, StringComparison.OrdinalIgnoreCase))
            return;

        var hasImages = CopilotHeaders.HasVisionInput(messages);
        foreach (var (key, value) in CopilotHeaders.BuildDynamicHeaders(messages, hasImages))
            request.Headers.TryAddWithoutValidation(key, value);
    }
}
