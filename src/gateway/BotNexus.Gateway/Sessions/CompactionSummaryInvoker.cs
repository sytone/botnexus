using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;

namespace BotNexus.Gateway.Sessions;

/// <summary>Outcome of one compaction summary model call.</summary>
/// <param name="Text">The concatenated summary text, or empty when none was produced.</param>
/// <param name="TransientFailure">Whether the attempt timed out or ended with a provider error.</param>
/// <param name="Usage">Provider-reported usage when the provider returned a completion.</param>
/// <param name="Complete">Whether the model ended its turn cleanly with text only (no tool calls).</param>
internal sealed record CompactionSummaryAttempt(string Text, bool TransientFailure, CompactionSummaryUsage? Usage, bool Complete = false);

/// <summary>
/// Executes one bounded compaction summary call: a per-attempt timeout, the cloud first-token
/// watchdog, credential resolution with the bounded auth retry, and separator-free text
/// concatenation. Shared by the flattened-transcript and live-context summary paths.
/// </summary>
internal sealed class CompactionSummaryInvoker(LlmClient llmClient, GatewayAuthManager? authManager, ILogger logger)
{
    /// <summary>
    /// Calls <paramref name="model"/> once. A per-attempt timeout is a transient failure of this
    /// model, not a caller cancellation; caller cancellation propagates.
    /// </summary>
    public async Task<CompactionSummaryAttempt> InvokeAsync(
        LlmModel model,
        ProviderContext context,
        GenerationOptions generation,
        CompactionOptions options,
        CancellationToken cancellationToken)
    {
        // #1652/#2025/#2077/#3417: always build execution options so the first-token cap applies,
        // route credentials through the shared seam, and keep the session's prompt-cache identity.
        // One linked timeout budget covers credential resolution and both bounded auth attempts.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        var attemptToken = timeoutCts.Token;

        AssistantMessage completion;
        try
        {
            var generationOptions = generation with
            {
                CancellationToken = attemptToken,
                UsagePurpose = BotNexus.Accounting.ProviderUsagePurpose.Compaction,
                UsageRunId = options.UsageRunId?.Value,
                UsageParentSessionId = options.UsageParentSessionId?.Value,
                MaxTokens = Math.Max(1, Math.Min(options.MaxSummaryChars,
                    model.MaxTokens > 0 ? model.MaxTokens : options.MaxSummaryChars))
            };
            var baseExecutionOptions = new ProviderExecutionOptions
            {
                StreamSetupTimeoutMs = LlmSessionCompactor.ResolveStreamSetupTimeoutMs(model, options)
            };
            // #3833/#4789: a credential rotated mid-flight costs one bounded retry, and each attempt
            // resolves its credential and Copilot authority together.
            completion = authManager is not null
                ? await authManager
                    .InvokeWithAuthRetryAsync(
                        model.Provider,
                        baseExecutionOptions,
                        async (attemptOptions, _) => await llmClient
                            .CompleteSimpleAsync(model, context, generationOptions, attemptOptions)
                            .WaitAsync(attemptToken)
                            .ConfigureAwait(false),
                        attemptToken)
                    .ConfigureAwait(false)
                : await llmClient
                    .CompleteSimpleAsync(model, context, generationOptions, baseExecutionOptions)
                    .WaitAsync(attemptToken)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Compaction summary model {ModelId} timed out after {Timeout}s.",
                model.Id, options.TimeoutSeconds);
            return new CompactionSummaryAttempt(string.Empty, true, null);
        }

        logger.LogDebug(
            "Compaction LLM response: {ContentItemCount} content item(s), TextContent items: {TextCount}",
            completion.Content.Count,
            completion.Content.OfType<TextContent>().Count());

        var usage = completion.Usage is { } reported
            ? new CompactionSummaryUsage(reported.Input, reported.CacheRead, reported.CacheWrite, reported.Output)
            : null;

        // #3425: streamed text blocks are concatenated with NO separator; a chunk boundary is
        // transport metadata. Whitespace-only blocks are dropped, never trimmed or altered.
        var result = string.Concat(
            completion.Content
                .OfType<TextContent>()
                .Select(content => content.Text)
                .Where(text => !string.IsNullOrWhiteSpace(text)));

        if (string.IsNullOrWhiteSpace(result))
        {
            logger.LogWarning(
                "Model {ModelId} returned no usable TextContent for compaction summary. " +
                "Raw content types: {Types}. StopReason: {StopReason}. ErrorMessage: {ErrorMessage}",
                model.Id,
                string.Join(", ", completion.Content.Select(c => c.GetType().Name)),
                completion.StopReason,
                completion.ErrorMessage ?? "(none)");
            // An error StopReason (e.g. a surfaced HTTP 421) is transient; a clean-but-empty one is not.
            return new CompactionSummaryAttempt(string.Empty, completion.StopReason == StopReason.Error, usage);
        }

        var complete = completion.StopReason == StopReason.Stop && !completion.Content.OfType<ToolCallContent>().Any();
        return new CompactionSummaryAttempt(result, false, usage, complete);
    }
}
