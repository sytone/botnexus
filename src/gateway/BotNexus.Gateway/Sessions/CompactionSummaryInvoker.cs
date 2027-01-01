using System.Text.RegularExpressions;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Utilities;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;

namespace BotNexus.Gateway.Sessions;

/// <summary>Outcome of one compaction summary model call.</summary>
/// <param name="Text">The concatenated summary text, or empty when none was produced.</param>
/// <param name="Failure">The classified failure when the attempt timed out, threw, or did not finish cleanly; otherwise null.</param>
/// <param name="Usage">Provider-reported usage when the provider returned a completion.</param>
/// <param name="Complete">Whether the model ended its turn cleanly with text only (no tool calls).</param>
internal sealed record CompactionSummaryAttempt(string Text, CompactionSummaryFailure? Failure, CompactionSummaryUsage? Usage, bool Complete = false);

/// <summary>Why one compaction summary call failed, classified so a fallback chain can react to it.</summary>
/// <param name="Message">The raw, untrusted provider failure text; redact and sanitise it before display.</param>
/// <param name="Class">Whether retrying this model, another model on the same provider, or nothing can help.</param>
/// <param name="TimedOut">Whether the failure was an attempt or provider idle timeout.</param>
internal sealed record CompactionSummaryFailure(string? Message, ProviderFailureClass Class, bool TimedOut);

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
                MaxTokens = OutputReserve(model, options)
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
            return new CompactionSummaryAttempt(string.Empty, TimedOut(options), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // #5314: any thrown provider failure, including ProviderPreparationException, belongs to
            // this model, not to the fallback chain.
            return new CompactionSummaryAttempt(
                string.Empty,
                new CompactionSummaryFailure(ex.Message, Classify(ex, ex.Message), IsTimeout(ex, ex.Message)),
                null);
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
        }

        var failure = completion.StopReason switch
        {
            // Caller cancellation propagates; an attempt-deadline abort is a timeout. Any partial
            // text from an aborted, failed, refused or filtered stream is never a usable summary.
            StopReason.Aborted when cancellationToken.IsCancellationRequested
                => throw new OperationCanceledException(cancellationToken),
            StopReason.Aborted when attemptToken.IsCancellationRequested => TimedOut(options),
            StopReason.Aborted => new CompactionSummaryFailure(
                completion.ErrorMessage ?? "stream aborted", ProviderFailureClass.Transient, TimedOut: false),
            StopReason.Error => new CompactionSummaryFailure(
                completion.ErrorMessage, Classify(null, completion.ErrorMessage), IsTimeout(null, completion.ErrorMessage)),
            StopReason.Refusal or StopReason.Sensitive => new CompactionSummaryFailure(
                completion.ErrorMessage ?? $"completion stopped with {completion.StopReason}", ProviderFailureClass.Terminal, TimedOut: false),
            _ => null
        };
        if (failure is not null)
            return new CompactionSummaryAttempt(string.Empty, failure, usage);

        if (string.IsNullOrWhiteSpace(result))
            return new CompactionSummaryAttempt(string.Empty, null, usage);

        var complete = completion.StopReason == StopReason.Stop && !completion.Content.OfType<ToolCallContent>().Any();
        return new CompactionSummaryAttempt(result, null, usage, complete);
    }

    // A provider idle deadline (for example a stalled response body) can fire before the attempt
    // deadline and arrive as an error result; it is still a timeout, not a provider refusal.
    private static readonly Regex TimeoutText = new(
        @"\btimed out\b|\bresponse body stalled\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The output token budget a summary call requests, which must fit the model window alongside the prompt.</summary>
    internal static int OutputReserve(LlmModel model, CompactionOptions options)
        => Math.Max(1, Math.Min(options.MaxSummaryChars, model.MaxTokens > 0 ? model.MaxTokens : options.MaxSummaryChars));

    private static CompactionSummaryFailure TimedOut(CompactionOptions options)
        => new($"timed out after {options.TimeoutSeconds}s", ProviderFailureClass.Transient, TimedOut: true);

    private static bool IsTimeout(Exception? exception, string? message)
        => exception is TimeoutException or ResponseBodyStalledException
           || (!string.IsNullOrEmpty(message) && TimeoutText.IsMatch(message));

    // Exhaustion wins over a transient status in the same text: "429 ... exceeded your quota" will not
    // clear by trying another model on the same account.
    private static ProviderFailureClass Classify(Exception? exception, string? message)
        => TransientErrorClassifier.IsExhaustion(message)
            ? ProviderFailureClass.Exhausted
            : exception is not null
                ? TransientErrorClassifier.Classify(exception)
                : TransientErrorClassifier.Classify(message);
}
