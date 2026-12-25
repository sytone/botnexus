using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the SilentReplies section's content and source dependencies.</summary>
public sealed class SilentRepliesSection() : ContextSection(
    "silent-replies", "Silent replies", 190, ContextPlacement.Capability, "silent_replies")
{
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => !context.IsMinimal;
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
        =>
        [
            $"Use {SilentReplyToken} ONLY when no user-visible reply is required.",
            "",
            "⚠️ Rules:",
            "- Valid cases: silent housekeeping, deliberate no-op ambient wakeups, or after a messaging tool already delivered the user-visible reply.",
            "- Never use it to avoid doing requested work or to end an actionable turn early.",
            "- It must be your ENTIRE message - nothing else",
            $"- Never append it to an actual response (never include \"{SilentReplyToken}\" in real replies)",
            "- Never wrap it in markdown or code blocks",
            "",
            $"❌ Wrong: \"Here's help... {SilentReplyToken}\"",
            $"❌ Wrong: \"{SilentReplyToken}\"",
            $"✅ Right: {SilentReplyToken}",
            ""
        ];

    private const string SilentReplyToken = "NO_REPLY";
}
