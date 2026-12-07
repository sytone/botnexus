using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the Voice section's content and source dependencies.</summary>
public sealed class VoiceSection() : ContextSection(
    "voice", "Voice preference", 160, ContextPlacement.Agent,
    owner: "agent-owner", scope: ContextScope.Agent, kind: ContextKind.Preference)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.TtsHint];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.Parameters.TtsHint);
    }

    /// <summary>Renders the Voice block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal, string? ttsHint)
    {
        if (isMinimal)
            return [];

        var hint = ContextText.NormalizeStructuredSection(ttsHint);
        if (string.IsNullOrWhiteSpace(hint))
            return [];

        return ["## Voice (TTS)", hint, ""];
    }
}
