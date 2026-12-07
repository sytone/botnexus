using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ReplyTags section's content and source dependencies.</summary>
public sealed class ReplyTagsSection() : ContextSection("reply-tags", "Reply tags", 140, ContextPlacement.Capability)
{
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => false;
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal);
    }

    /// <summary>Renders the ReplyTags block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal)
    {
        if (isMinimal)
            return [];

        return
        [
            "## Reply Tags",
            "To request a native reply/quote on supported surfaces, include one tag in your reply:",
            "- Reply tags must be the very first token in the message (no leading text/newlines): [[reply_to_current]] your reply.",
            "- [[reply_to_current]] replies to the triggering message.",
            "- Prefer [[reply_to_current]]. Use [[reply_to:<id>]] only when an id was explicitly provided (e.g. by the user or a tool).",
            "Whitespace inside the tag is allowed (e.g. [[ reply_to_current ]] / [[ reply_to: 123 ]]).",
            "Tags are stripped before sending; support depends on the current channel config.",
            ""
        ];
    }
}
