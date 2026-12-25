using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot;

/// <summary>Applies explicit advertised thinking capabilities before ordinary legacy family fallback.</summary>
internal static class CopilotThinkingPolicy
{
    internal static bool IsAdaptive(LlmModel model) => CopilotResolvedModelDescriptors.Get(model).AdaptiveThinking
        ?? CopilotMessagesProvider.IsAdaptiveThinkingModel(model.Id);

    internal static bool IsDisabled(LlmModel model) => CopilotResolvedModelDescriptors.Get(model).ReasoningEffort is { } efforts
        && !efforts.Any(static effort => effort is "low" or "medium" or "high" or "xhigh" or "max");

    internal static string? SelectEffort(LlmModel model, string? requested)
    {
        var advertised = CopilotResolvedModelDescriptors.Get(model).ReasoningEffort;
        if (advertised is null)
            return requested;
        if (requested is null)
            return null;
        return CopilotEffortCapabilityCache.SelectClosest(requested,
            advertised.Where(static effort => effort is "low" or "medium" or "high" or "xhigh" or "max"));
    }
}
