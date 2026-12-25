using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the ConversationTodo section's content and source dependencies.</summary>
public sealed class ConversationTodoSection() : ContextSection(
    "conversation-todo", "Conversation working state", 128, ContextPlacement.Conversation, "conversation_todo",
    owner: "conversation-owner", scope: ContextScope.Conversation, kind: ContextKind.Context)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) =>
        ConversationDependencies(GetGatewayData(context).Parameters.ConversationContext);
    /// <inheritdoc/>
    protected override bool IsEligible(ContextResolutionContext context) => HasConversationTodo(context);
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext
            ?? throw new InvalidOperationException("ConversationContext is required for BuildConversationTodoSection.");

        // #2984: RunStartedAt (cron only) splits this run's agenda from earlier runs' minutes. The
        // gate above must use the SAME arguments, or a section could be admitted and then render empty.
        return TodoContextFormatter.BuildSection(conversationContext.Todo, conversationContext.RunStartedAt);
    }

    private static bool HasConversationTodo(ContextResolutionContext context)
    {
        var conversationContext = GetGatewayData(context).Parameters.ConversationContext;
        return conversationContext is not null
               && TodoContextFormatter.BuildSection(conversationContext.Todo, conversationContext.RunStartedAt).Count > 0;
    }
}
