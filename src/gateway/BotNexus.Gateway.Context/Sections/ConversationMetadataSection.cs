using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ConversationMetadata section's content and source dependencies.</summary>
public sealed class ConversationMetadataSection() : ContextSection(
    "conversation-context", "Conversation context", 125, ContextPlacement.Conversation,
    owner: "conversation-owner", scope: ContextScope.Conversation, kind: ContextKind.Context)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) =>
        ConversationDependencies(GetGatewayData(context).Parameters.ConversationContext);
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => HasConversationContext(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext
            ?? throw new InvalidOperationException("Conversation context is required.");

        List<string> lines =
        [
            "## Conversation Context",
            $"- **ID**: {conversationContext.ConversationId}",
            $"- **Title**: {conversationContext.Title}"
        ];

        if (!string.IsNullOrWhiteSpace(conversationContext.Purpose))
            lines.Add($"- **Purpose**: {conversationContext.Purpose}");

        return lines;
    }

    private static bool HasConversationContext(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext;
        return conversationContext is not null &&
               (!string.IsNullOrWhiteSpace(conversationContext.Purpose) ||
                !string.Equals(conversationContext.Title, "New conversation", StringComparison.Ordinal));
    }
}
