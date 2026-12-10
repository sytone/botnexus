using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ConversationInstructions section's content and source dependencies.</summary>
public sealed class ConversationInstructionsSection() : ContextSection(
    "conversation-instructions", "Conversation instructions", 127, ContextPlacement.Conversation,
    owner: "conversation-owner", scope: ContextScope.Conversation)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.ConversationContext?.Instructions];
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => HasConversationInstructions(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext
            ?? throw new InvalidOperationException("ConversationContext is required for BuildConversationInstructionsSection.");

        return
        [
            "## Conversation Instructions",
            conversationContext.Instructions ?? throw new InvalidOperationException("Conversation instructions are required.")
        ];
    }

    private static bool HasConversationInstructions(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext;
        return conversationContext is not null &&
               !string.IsNullOrWhiteSpace(conversationContext.Instructions);
    }
}
