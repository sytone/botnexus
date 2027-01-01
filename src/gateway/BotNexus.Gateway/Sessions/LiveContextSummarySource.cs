using System.Text.Json;
using BotNexus.Agent.Core.ExtensionPoints.Messages;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.Text;
using BotNexus.Gateway.Abstractions.Sessions;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using ProviderUserMessage = BotNexus.Agent.Providers.Core.Models.UserMessage;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// #5318: summarizes inside the session's live provider context. The request reuses the exact
/// system prompt, tool definitions, native message history (including full tool results) and
/// model of the running session, then appends the summary instruction as the final user message,
/// so the provider can serve the shared prefix from its prompt cache.
/// </summary>
internal sealed class LiveContextSummarySource : ILiveContextSummarySource
{
    // A fixed allowance per image: base64 length says nothing about provider image token cost.
    internal const int ImageTokenEstimate = 1_600;

    private readonly CompactionSummaryInvoker _invoker;
    private readonly LlmModel _model;
    private readonly ProviderContext _context;
    private readonly GenerationOptions _generation;

    /// <summary>Creates a source over an already projected provider context.</summary>
    public LiveContextSummarySource(
        CompactionSummaryInvoker invoker,
        LlmModel model,
        ProviderContext context,
        GenerationOptions generation)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(generation);
        _invoker = invoker;
        _model = model;
        _context = context;
        _generation = generation;
    }

    /// <summary>
    /// Captures the live context of a running agent with the same projection the agent loop uses
    /// for its provider turns, and the same generation settings that shape the cached request.
    /// </summary>
    public static async Task<LiveContextSummarySource> FromAgentStateAsync(
        CompactionSummaryInvoker invoker,
        AgentState state,
        GenerationOptions baseline,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(baseline);
        var messages = await DefaultProviderMessageTransformer
            .TransformAsync(state.Messages, cancellationToken)
            .ConfigureAwait(false);
        var tools = state.Tools.Count == 0
            ? null
            : state.Tools
                .Select(static tool => new Tool(tool.Definition.Name, tool.Definition.Description, tool.Definition.Parameters))
                .ToList();
        var generation = baseline with { Reasoning = state.ThinkingLevel, SessionId = sessionId.Value };
        return new LiveContextSummarySource(invoker, state.Model, new ProviderContext(state.SystemContext, messages, tools), generation);
    }

    /// <inheritdoc />
    public async Task<LiveContextSummaryResult> SummarizeAsync(
        string instruction,
        CompactionOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        ArgumentNullException.ThrowIfNull(options);

        var window = ResolveWindow();
        if (window <= 0)
            return LiveContextSummaryResult.Unavailable($"model {_model.Id} has no known context window");

        var outputReserve = CompactionSummaryInvoker.OutputReserve(_model, options);
        var required = EstimateTokens(_context) + TokenEstimator.EstimateTokens(instruction) + outputReserve;
        if (required > window)
            return LiveContextSummaryResult.Unavailable(
                $"live context needs ~{required} tokens but model {_model.Id} allows {window}");

        var request = _context with
        {
            Messages =
            [
                .. _context.Messages,
                new ProviderUserMessage(new UserMessageContent(instruction), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            ]
        };
        var attempt = await _invoker
            .InvokeAsync(_model, request, _generation, options, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(attempt.Text))
            return new LiveContextSummaryResult(LiveContextSummaryStatus.Failed, string.Empty, _model.Id, attempt.Usage,
                attempt.Failure is { } failure
                    ? $"{failure.Class.ToString().ToLowerInvariant()} failure"
                    : "empty response");

        // The live request advertises tools: planning text before a tool call, or partial text
        // from a truncated/failed turn, is not a complete handoff.
        return attempt.Complete
            ? new LiveContextSummaryResult(LiveContextSummaryStatus.Completed, attempt.Text, _model.Id, attempt.Usage, null)
            : new LiveContextSummaryResult(LiveContextSummaryStatus.Failed, string.Empty, _model.Id, attempt.Usage,
                "incomplete response (tool call or non-stop finish)");
    }

    /// <inheritdoc />
    public bool ContainsToolResults(IReadOnlyCollection<string> toolCallIds)
    {
        ArgumentNullException.ThrowIfNull(toolCallIds);
        if (toolCallIds.Count == 0)
            return true;

        var present = _context.Messages.OfType<ToolResultMessage>()
            .Select(static result => result.ToolCallId)
            .ToHashSet(StringComparer.Ordinal);
        return toolCallIds.All(present.Contains);
    }

    // The generation window is already resolved for this run (including a selected extended tier).
    private int ResolveWindow()
        => _generation.ContextWindow is > 0 and var resolved ? resolved : _model.ContextWindow;

    internal static int EstimateTokens(ProviderContext context)
    {
        long tokens = TokenEstimator.EstimateTokens(context.SystemContext);
        foreach (var tool in context.Tools ?? [])
            tokens += TokenEstimator.EstimateTokens(tool.Name) + TokenEstimator.EstimateTokens(tool.Description)
                + TokenEstimator.EstimateTokens(tool.Parameters.GetRawText());

        foreach (var message in context.Messages)
        {
            tokens += message switch
            {
                ProviderUserMessage { Content.Text: { } text } => TokenEstimator.EstimateTokens(text),
                ProviderUserMessage user => EstimateBlocks(user.Content.Blocks ?? []),
                AssistantMessage assistant => EstimateBlocks(assistant.Content),
                ToolResultMessage result => TokenEstimator.EstimateTokens(result.ToolName) + EstimateBlocks(result.Content),
                _ => 0
            };
        }

        return (int)Math.Min(int.MaxValue, tokens);
    }

    private static long EstimateBlocks(IEnumerable<ContentBlock> blocks)
        => blocks.Sum(static block => (long)(block switch
        {
            TextContent text => TokenEstimator.EstimateTokens(text.Text),
            ThinkingContent thinking => TokenEstimator.EstimateTokens(thinking.Thinking),
            ImageContent => ImageTokenEstimate,
            ToolCallContent call => TokenEstimator.EstimateTokens(call.Name)
                + TokenEstimator.EstimateTokens(JsonSerializer.Serialize(call.Arguments)),
            _ => 0
        }));
}
