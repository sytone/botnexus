using BotNexus.Domain.Text;
using System.Collections.Concurrent;
using System.Text;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Security;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Domain.Primitives;
using BotNexus.Agent.Core.Loop;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using ProviderContext = BotNexus.Agent.Providers.Core.Models.Context;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Sessions;

public sealed class LlmSessionCompactor : ISessionCompactor
{
    private readonly LlmClient _llmClient;
    private readonly ILogger<LlmSessionCompactor> _logger;
    private readonly ISecretRedactor? _redactor;
    private readonly IOptionsMonitor<PlatformConfig>? _platformConfig;
    private readonly GatewayAuthManager? _authManager;
    private readonly AuxiliaryModelBoundary? _modelBoundary;
    private readonly IAgentRegistry? _agentRegistry;

    /// <summary>
    /// #3362: the seam through which the history snapshot is READ. Defaults to
    /// <c>GatewaySession.SnapshotHistoryForCompaction</c>. It exists so a read FAILURE is a
    /// representable, testable state: before this, the only way a snapshot could be empty was for
    /// the session to be empty, so the compactor had no vocabulary for "the read broke" and
    /// stamped <see cref="CompactionSkipReason.EmptyHistory"/> either way.
    /// </summary>
    private readonly Func<GatewaySession, HistorySnapshot> _historySnapshotReader;
    private readonly CompactionSummaryInvoker _summaryInvoker;


    /// <summary>
    /// Tracks consecutive compaction failures per session for circuit breaker logic.
    /// After <see cref="MaxConsecutiveFailures"/> consecutive failures the breaker opens for that
    /// session, but only for a bounded cooldown window (see <see cref="BreakerState"/> and
    /// <see cref="CompactionOptions.CircuitBreakerCooldownSeconds"/>) rather than permanently — a
    /// transient provider outage must not wedge a session until the gateway restarts.
    /// </summary>
    private readonly ConcurrentDictionary<string, BreakerState> _breaker = new();

    /// <summary>
    /// Per-session circuit-breaker bookkeeping: how many consecutive failures have occurred and when
    /// the most recent one happened. The breaker is considered open once
    /// <see cref="Count"/> reaches <see cref="MaxConsecutiveFailures"/>, and stays open until the
    /// cooldown window elapses past <see cref="LastFailureUtc"/>, after which it auto-resets.
    /// </summary>
    private sealed record BreakerState(int Count, DateTimeOffset LastFailureUtc);

    /// <summary>
    /// Maximum consecutive compaction failures before the circuit breaker opens.
    /// </summary>
    internal const int MaxConsecutiveFailures = 3;

    /// <summary>
    /// Maximum characters per entry content in the summarization prompt.
    /// Tool results and long assistant messages are truncated to this length
    /// to prevent the prompt from exceeding model context limits.
    /// </summary>
    internal const int MaxEntryContentCharsInPrompt = 500;

    /// <summary>
    /// Maximum total characters for the summarization prompt.
    /// If the prompt exceeds this after truncation, older entries are dropped.
    /// Based on ~80% of a 128K token model's input capacity at the Latin-script ratio of ~4 chars
    /// per token. This is a CHARACTER cap on the prompt, not a token estimate, so it is deliberately
    /// script-blind: a CJK prompt of this length costs more tokens and is bounded by the model's own
    /// input limit rather than by this constant.
    /// </summary>
    internal const int MaxSummarizationPromptChars = 400_000;

    /// <summary>
    /// Creates the compactor. <paramref name="modelBoundary"/> keeps summary candidates inside the
    /// session's authority boundary (#4789). It is required whenever <paramref name="authManager"/> is
    /// supplied, because a caller that can authenticate tenant instances must also keep their content
    /// inside the tenant.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="authManager"/> is supplied without <paramref name="modelBoundary"/>.</exception>
    public LlmSessionCompactor(LlmClient llmClient, ILogger<LlmSessionCompactor> logger, ISecretRedactor? redactor = null, IOptionsMonitor<PlatformConfig>? platformConfig = null, GatewayAuthManager? authManager = null, Func<GatewaySession, HistorySnapshot>? historySnapshotReader = null, IAgentRegistry? agentRegistry = null, AuxiliaryModelBoundary? modelBoundary = null)
    {
        if (authManager is not null && modelBoundary is null)
            throw new ArgumentNullException(nameof(modelBoundary), "An auth manager requires the auxiliary model boundary so compaction cannot leave a tenant.");

        _llmClient = llmClient;
        _logger = logger;
        _redactor = redactor;
        _platformConfig = platformConfig;
        _authManager = authManager;
        _modelBoundary = modelBoundary;
        _agentRegistry = agentRegistry;
        _historySnapshotReader = historySnapshotReader ?? (static session => session.SnapshotHistoryForCompaction());
        _summaryInvoker = new CompactionSummaryInvoker(llmClient, authManager, logger);
    }


    /// <summary>
    /// #2522: session metadata key carrying the provider's LAST REPORTED prompt-token count for the
    /// session, i.e. the real input cost of the previous turn including system prompt, tool schemas
    /// and workspace-injected files.
    ///
    /// The producer seam is live: <c>ProviderTokenUsageRecorder.Record</c> writes this key from the
    /// streaming path (<c>StreamingSessionHelper</c>'s <c>MessageEnd</c>) and from every blocking
    /// <c>PromptAsync</c> path (<c>GatewayHost</c>, <c>CronTrigger</c>, <c>SoulTrigger</c>,
    /// <c>HeartbeatTrigger</c>).
    ///
    /// The read remains OPPORTUNISTIC: the key is legitimately absent for a provider that reports no
    /// usage, and for any session whose first turn has not completed yet. Absence must therefore be
    /// treated as "unavailable" and never as zero - a fabricated zero would make the ratio
    /// computable and wrong.
    ///
    /// #3592: the LIFETIME of this key is "last completed provider request", which stops describing
    /// the current context the moment a successful compaction mutates history between two requests.
    /// <see cref="CompactAsync"/> therefore REMOVES it at the successful commit point (and only
    /// there - a Skipped/Failed outcome sheds nothing, so its measurement is still accurate).
    /// </summary>
    internal const string ProviderPromptTokensMetadataKey = "lastProviderPromptTokens";

    /// <summary>
    /// #3681: session metadata key recording the fingerprint of a visible-entry population that a
    /// SUCCESSFUL compaction failed to shrink below <see cref="CompactionOptions.LargestEntryBytesThreshold"/>.
    ///
    /// The #1599 bloat trigger evaluates the largest LLM-visible entry, but <see cref="SplitHistory"/>
    /// prefers the most recent <c>PreservedTurns</c> user turns within the token budget. When an oversized entry fits
    /// inside that preserved tail the cut SUCCEEDS - it sheds the older entries, resets the circuit
    /// breaker, and leaves the oversized entry visible and still the maximum. <see cref="ShouldCompact"/>
    /// then returns true again on the next turn for the same reason, forever, with the transcript growing
    /// each cycle. Because the cut is a success, neither the circuit breaker nor the #2460 no-split guard
    /// engages.
    ///
    /// The recorded value fingerprints the oversized population rather than a boolean latch, so the
    /// suppression is scoped to the UNCHANGED entry: a new oversized entry, or the oversized entry
    /// becoming historical / being removed, changes the fingerprint and re-arms the trigger. Only the
    /// BYTE signal is suppressed - token-estimate and provider-token pressure are untouched.
    ///
    /// Written and cleared only at the successful commit point in <see cref="CompactAsync"/>, alongside
    /// <see cref="ProviderPromptTokensMetadataKey"/>, so a Skipped/Failed outcome (history unchanged)
    /// records nothing. A lifecycle reset starts a new session with fresh metadata, which clears it.
    /// </summary>
    internal const string IneffectiveByteCompactionMetadataKey = "ineffectiveByteCompactionSignature";

    /// <summary>
    /// #2522 measure-first: the two token numbers a compaction decision is made against, and their
    /// ratio. <paramref name="EstimatedTokens"/> is the local <see cref="TokenEstimator"/> estimate
    /// over LLM-visible entries only - CJK code points weighted at ~1 token each and other characters
    /// at ~1/4 (#3655). It excludes the system prompt, tool schemas and workspace-injected files, so
    /// it still systematically UNDER-counts real context; script weighting removes a fourth,
    /// multiplicative source of under-count, it does not make the estimate exact.
    /// <paramref name="ProviderPromptTokens"/> is the provider's reported prompt-token count when one
    /// is reachable (see <see cref="ProviderPromptTokensMetadataKey"/>), else <c>null</c>.
    /// <paramref name="Ratio"/> is provider/estimated when both are usable, else <c>null</c>.
    /// </summary>
    /// <param name="EstimatedTokens">Local estimator output over LLM-visible entries.</param>
    /// <param name="ProviderPromptTokens">Provider-reported prompt tokens, or null when unreachable.</param>
    /// <param name="Ratio">ProviderPromptTokens / EstimatedTokens, or null when not computable.</param>
    internal readonly record struct CompactionTokenMeasurement(
        int EstimatedTokens,
        int? ProviderPromptTokens,
        double? Ratio)
    {
        /// <summary>Human/log-readable provider count ("unavailable" when no producer has written one).</summary>
        public string ProviderPromptTokensDisplay =>
            ProviderPromptTokens.HasValue ? ProviderPromptTokens.Value.ToString() : "unavailable";

        /// <summary>Human/log-readable ratio ("unavailable" when not computable).</summary>
        public string RatioDisplay =>
            Ratio.HasValue ? Ratio.Value.ToString("0.00") : "unavailable";
    }

    /// <summary>
    /// #2522: builds the measure-first token measurement for a session (estimator output, provider
    /// prompt tokens if reachable, and their ratio). Pure and side-effect free.
    /// </summary>
    /// <param name="session">The session whose visible context is measured.</param>
    /// <param name="estimatedTokens">Pre-computed estimator output to pair with the provider count.</param>
    /// <returns>The measurement.</returns>
    internal static CompactionTokenMeasurement MeasureTokens(Session session, int estimatedTokens)
    {
        var provider = ReadProviderPromptTokens(session);
        double? ratio = provider.HasValue && provider.Value > 0 && estimatedTokens > 0
            ? (double)provider.Value / estimatedTokens
            : null;
        return new CompactionTokenMeasurement(estimatedTokens, provider, ratio);
    }

    /// <summary>
    /// #2522: minimum provider/estimate ratio that counts as a real UNIT MISMATCH rather than
    /// estimator noise. The local script-weighted estimator is inherently approximate (tokenizer variance,
    /// message framing overhead), so ratios in the 1.0-1.5 band are expected even when nothing is
    /// missing from the estimator's view. Only above this do we treat the divergence as evidence
    /// that the trigger fired on context the split walk cannot see, and normalise the cut plan.
    /// </summary>
    internal const double MinMaterialProviderRatio = 1.5;

    /// <summary>
    /// #2522: upper clamp on the provider/estimate ratio used to scale the keep-recent budget.
    /// Rationale: the ratio is derived from the PREVIOUS turn's provider count, which can be a wild
    /// outlier (a one-off giant tool schema payload, a workspace file injection that has since been
    /// removed, or a provider that reports cache-read tokens in the prompt count). Letting an
    /// unbounded ratio drive the cut plan would let one bad sample shred the retained tail. 4.0 is
    /// chosen because it is roughly the worst plausible steady-state overhead of everything the
    /// estimator cannot see (system prompt + tool schemas + injected workspace files) relative to
    /// the visible transcript; beyond that the number is far more likely to be noise than signal.
    /// </summary>
    internal const double MaxProviderRatioScale = 4.0;

    /// <summary>
    /// #2522: floor on the SCALED keep-recent budget. Scaling must never collapse the retained tail
    /// to nothing or to a single turn - the agent would lose the user's current request along with
    /// the context it fired on, which is a worse failure than compacting slightly too little. Two
    /// user turns is the smallest tail that still preserves a request plus its immediate predecessor.
    /// The floor is only applied when the caller asked for MORE than the floor; a caller that
    /// deliberately requested a 1-turn tail keeps it.
    /// </summary>
    internal const int MinScaledPreservedTurns = 2;

    /// <summary>
    /// Plans in local-estimate units while the trigger may use provider counts. Reuse the
    /// bounded ratio calibration so one noisy previous request cannot erase the working tail.
    /// </summary>
    internal static int ResolvePostCompactionTargetTokens(CompactionOptions options, CompactionTokenMeasurement measurement)
    {
        var scale = Math.Clamp(measurement.Ratio ?? 1.0, 1.0, MaxProviderRatioScale);
        return Math.Max(1, (int)Math.Floor(CompactionThreshold.Resolve(options) / (2 * scale)));
    }

    /// <summary>
    /// #2522 unit normalisation: the compaction trigger fires in one unit (provider prompt tokens,
    /// which include the system prompt, tool schemas and workspace-injected files) while the split
    /// walk plans the retained tail in another (the local script-weighted estimate over LLM-visible entries).
    /// When the measured provider/estimate ratio is materially above 1 the requested keep-recent
    /// budget is divided by that ratio so the retained tail is sized in the units the trigger used.
    ///
    /// FAILS SAFE, NOT CLOSED: when no provider count is reachable the ratio is null and the
    /// requested budget is returned UNCHANGED, so an unmeasurable session behaves exactly as it did
    /// before this change. The scale is clamped by <see cref="MaxProviderRatioScale"/> and the result
    /// floored by <see cref="MinScaledPreservedTurns"/>.
    /// </summary>
    /// <param name="requestedPreservedTurns">The configured keep-recent budget, in user turns.</param>
    /// <param name="measurement">The measurement produced by <see cref="MeasureTokens"/>.</param>
    /// <returns>The keep-recent budget to plan the cut with.</returns>
    internal static int ScalePreservedTurns(int requestedPreservedTurns, CompactionTokenMeasurement measurement)
    {
        if (requestedPreservedTurns <= 0)
        {
            // A non-positive budget already means "summarize everything"; scaling is meaningless.
            return requestedPreservedTurns;
        }

        var ratio = measurement.Ratio;
        if (!ratio.HasValue || ratio.Value < MinMaterialProviderRatio)
        {
            // No provider measurement, or the divergence is within estimator noise: unchanged.
            return requestedPreservedTurns;
        }

        var scale = Math.Min(ratio.Value, MaxProviderRatioScale);
        // Round UP so normalisation never over-cuts by a fractional turn.
        var scaled = (int)Math.Ceiling(requestedPreservedTurns / scale);

        // Never grow the tail, and never drop below the floor (unless the caller was already below).
        scaled = Math.Min(scaled, requestedPreservedTurns);
        var floor = Math.Min(MinScaledPreservedTurns, requestedPreservedTurns);
        return Math.Max(scaled, floor);
    }

    private static int? ReadProviderPromptTokens(Session session)
    {
        if (session.Metadata is null ||
            !session.Metadata.TryGetValue(ProviderPromptTokensMetadataKey, out var raw) ||
            raw is null)
        {
            return null;
        }

        return SessionMetadataValues.TryReadInt32(raw, out var tokens) && tokens > 0 ? tokens : null;
    }

    /// <summary>
    /// #3534: evaluates the two TOKEN-unit compaction triggers against a measurement, so
    /// <see cref="ShouldCompact"/> and the #1574 &quot;still above threshold&quot; fallback gate in
    /// <see cref="CompactAsync"/> can never disagree about whether a session is over budget.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The estimate trigger is the historical one: the local <see cref="TokenEstimator"/> count over
    /// LLM-visible entries (CJK ~1 token per code point, other characters ~1/4 - #3655). It still
    /// UNDER-counts, because it cannot see the system prompt, the tool schemas, or
    /// workspace-injected files.
    /// </para>
    /// <para>
    /// The provider trigger (#3534) closes exactly that blind spot. <c>lastProviderPromptTokens</c>
    /// is the provider's own count of what the previous call actually cost, so it includes
    /// everything the estimator misses. It was already read by <see cref="MeasureTokens"/> and used
    /// to normalise the cut plan, but nothing consumed it as a TRIGGER - a session could sit at
    /// 999,306 provider prompt tokens against a 120,000 threshold and never compact, until the
    /// provider returned an empty completion because the window was exhausted. Both signals are
    /// additive: whichever trips first wins, matching the #1599 bloat trigger's contract.
    /// </para>
    /// <para>
    /// A null provider count means &quot;unavailable&quot;, never zero, so an unmeasured session
    /// behaves exactly as it did before this change.
    /// </para>
    /// </remarks>
    internal static (bool estimateTrigger, bool providerTrigger, int threshold) EvaluateTokenTriggers(
        CompactionTokenMeasurement measurement,
        CompactionOptions options)
    {
        var threshold = CompactionThreshold.Resolve(options);
        var estimateTrigger = measurement.EstimatedTokens > threshold;
        var providerTrigger = measurement.ProviderPromptTokens is int provider && provider > threshold;
        return (estimateTrigger, providerTrigger, threshold);
    }

    public bool ShouldCompact(Session session, CompactionOptions options)
    {
        var estimatedTokens = EstimateVisibleTokenCount(session);
        var measurement = MeasureTokens(session, estimatedTokens);
        var (tokenTrigger, providerTrigger, threshold) = EvaluateTokenTriggers(measurement, options);

        // #1599: bloat-aware trigger. A session can be dominated by a small number of enormous
        // low-value entries (e.g. a raw transcript dump) whose total still sits under the token
        // threshold. Make a single oversized *visible* entry eligible for compaction on its own.
        // Additive: whichever of the token-count or per-entry-byte signal trips first wins.
        var (rawBloatTrigger, largestEntryBytes) = EvaluateLargestVisibleEntryBytes(session, options.LargestEntryBytesThreshold);

        // #3681: suppress the byte signal when the previous SUCCESSFUL compaction already proved it
        // cannot be acted upon - i.e. the oversized entry is in the preserved tail, so a cut sheds the
        // older entries and leaves the maximum exactly where it was. Comparing FINGERPRINTS (not a
        // boolean latch) keeps the suppression scoped to the unchanged population: a new oversized
        // entry, or the recorded one going historical, changes the signature and re-arms the trigger.
        var currentSignature = BuildOversizedSignature(session.History, options.LargestEntryBytesThreshold);
        var suppressedSignature = ReadIneffectiveByteCompactionSignature(session);
        var bloatSuppressed = rawBloatTrigger
            && currentSignature is not null
            && string.Equals(currentSignature, suppressedSignature, StringComparison.Ordinal);
        var bloatTrigger = rawBloatTrigger && !bloatSuppressed;

        if (bloatSuppressed)
        {
            _logger.LogInformation(
                "Byte-based compaction trigger suppressed for session {SessionId}: the previous successful " +
                "compaction did not reduce the largest visible entry ({LargestBytes} bytes, threshold " +
                "{ByteThreshold}) - it sits inside the preserved tail. Signature {Signature}. Token and " +
                "provider-token pressure remain active.",
                session.SessionId,
                largestEntryBytes,
                options.LargestEntryBytesThreshold,
                currentSignature);
        }

        var shouldCompact = tokenTrigger || providerTrigger || bloatTrigger;

        // #3534: this decision was previously logged at Debug ONLY, which production log levels
        // filter out. When a session silently failed to compact there was therefore zero forensic
        // trace - diagnosing the original incident required a source trace plus a direct SQLite
        // query against sessions.db. Any decision that TRIGGERS, and any measurement that is over
        // threshold in either unit, is now recorded at Information so the reason survives in the
        // logs. The quiet, healthy, under-threshold case stays at Debug so steady-state volume is
        // unchanged.
        const string template =
            "ShouldCompact check for session {SessionId}: estimated {EstimatedTokens} tokens " +
            "(estimateTrigger {EstimateTrigger}), threshold {Threshold} (window {Window} * ratio {Ratio}, ceiling {Ceiling}), " +
            "largestVisibleEntry {LargestBytes} bytes (byteThreshold {ByteThreshold}, bloatTrigger {BloatTrigger}), " +
            "providerPromptTokens {ProviderPromptTokens} (providerTrigger {ProviderTrigger}), " +
            "providerToEstimateRatio {TokenRatio}, result: {ShouldCompact}";

        var level = shouldCompact ? LogLevel.Information : LogLevel.Debug;

        _logger.Log(
            level,
            template,
            session.SessionId,
            estimatedTokens,
            tokenTrigger,
            threshold,
            options.ContextWindowTokens,
            options.TokenThresholdRatio,
            options.CompactionTokenCeiling,
            largestEntryBytes,
            options.LargestEntryBytesThreshold,
            bloatTrigger,
            measurement.ProviderPromptTokensDisplay,
            providerTrigger,
            measurement.RatioDisplay,
            shouldCompact);

        return shouldCompact;
    }

    public async Task<CompactionResult> CompactAsync(
        GatewaySession session,
        CompactionOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PreservedTailTokens);

        // Circuit breaker: skip compaction if this session has failed too many times *recently*.
        // The breaker opens after MaxConsecutiveFailures but auto-resets once the cooldown window has
        // elapsed, so a transient provider outage (e.g. a burst of HTTP 421s) cannot wedge a session
        // until the gateway restarts.
        var sessionKey = session.SessionId.Value;
        var cooldown = TimeSpan.FromSeconds(
            options.CircuitBreakerCooldownSeconds > 0 ? options.CircuitBreakerCooldownSeconds : 600);
        if (_breaker.TryGetValue(sessionKey, out var breakerState) &&
            breakerState.Count >= MaxConsecutiveFailures)
        {
            var elapsed = DateTimeOffset.UtcNow - breakerState.LastFailureUtc;
            if (elapsed < cooldown)
            {
                _logger.LogWarning(
                    "Compaction circuit breaker OPEN for session {SessionId}: " +
                    "{Failures} consecutive failures. Cooling down for {Remaining:0}s more before retrying.",
                    sessionKey, breakerState.Count, (cooldown - elapsed).TotalSeconds);
                return CompactionResult.Skipped(skipReason: CompactionSkipReason.CircuitBreakerOpen);
            }

            // Cooldown elapsed: clear the breaker and allow this attempt through.
            _breaker.TryRemove(sessionKey, out _);
            _logger.LogInformation(
                "Compaction circuit breaker cooldown elapsed for session {SessionId} after {Elapsed:0}s. " +
                "Retrying compaction.",
                sessionKey, elapsed.TotalSeconds);
        }

        // Atomic snapshot: history copy + destructive-mutation version + count, all
        // captured under the runtime lock. The compactor operates only on this
        // immutable snapshot below; live `session.History` is not read again until
        // the caller applies the result via TryReplaceHistoryFromSnapshot (#532).
        //
        // #3362: the READ is fenced on its own. A failure here (I/O, permissions,
        // deserialization, store unavailable) is NOT an empty history and must not be reported as
        // one. The catch is deliberately narrow in EFFECT rather than in shape: it filters out
        // OperationCanceledException so caller cancellation still propagates, and it re-stamps
        // nothing else about the pipeline - it only names the branch.
        HistorySnapshot snap;
        try
        {
            snap = _historySnapshotReader(session);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var readFailures = RecordFailure(sessionKey);
            _logger.LogWarning(
                ex,
                "Compaction could not READ history for session {SessionId} ({ExceptionType}); " +
                "history is unchanged and this is NOT an empty session. Consecutive failures: {Failures}.",
                sessionKey, ex.GetType().Name, readFailures);
            return CompactionResult.Skipped(skipReason: CompactionSkipReason.HistoryReadFailed);
        }

        var history = snap.Entries;
        if (history.Count == 0)
        {
            return CompactionResult.Skipped(snap.DestructiveVersion, snap.Count, skipReason: CompactionSkipReason.EmptyHistory);
        }

        // Phase 3a: compaction operates on the "LLM-visible" projection only. Already-historical
        // entries from prior compactions, and crash sentinels, are passed through verbatim and
        // must never be re-summarised. The visibility predicate is centralised in
        // SessionContextProjector (Phase 3b, #534).
        var visible = history.Where(SessionContextProjector.IsVisibleInLiveContext).ToList();

        // #2522: normalise the keep-recent budget into the same units the trigger fired in. When no
        // provider prompt-token count is reachable this returns options.PreservedTurns unchanged.
        // The token retention cap below applies independently to both cases.
        var hadProviderTokens = session.Metadata.TryGetValue(ProviderPromptTokensMetadataKey, out var providerTokens);
        var hadByteSignature = session.Metadata.TryGetValue(IneffectiveByteCompactionMetadataKey, out var byteSignature);
        var planMeasurement = MeasureTokens(session.Session, EstimateVisibleTokenCountFromEntries(visible));
        var effectivePreservedTurns = ScalePreservedTurns(options.PreservedTurns, planMeasurement);
        if (effectivePreservedTurns != options.PreservedTurns)
        {
            _logger.LogInformation(
                "Compaction keep-recent budget normalised for session {SessionId}: PreservedTurns {Requested} -> " +
                "{Effective} (estimated {EstimatedTokens} tokens, providerPromptTokens {ProviderPromptTokens}, " +
                "providerToEstimateRatio {TokenRatio}, maxScale {MaxScale}, floor {Floor}).",
                session.SessionId,
                options.PreservedTurns,
                effectivePreservedTurns,
                planMeasurement.EstimatedTokens,
                planMeasurement.ProviderPromptTokensDisplay,
                planMeasurement.RatioDisplay,
                MaxProviderRatioScale,
                MinScaledPreservedTurns);
        }

        var turnSplit = SplitHistory(visible, effectivePreservedTurns);
        var (toSummarize, toPreserve, mandatoryTokens, exceedsBudget) = BoundPreservedTail(
            visible, turnSplit.toSummarize.Count, options.PreservedTailTokens, options.PreserveLatestRequest);
        if (exceedsBudget)
        {
            var failures = RecordFailure(sessionKey);
            _logger.LogWarning(
                "Compaction aborted for session {SessionId}: {Reason}. Mandatory context estimates {MandatoryTokens} " +
                "tokens, exceeding the {Budget} preserved-tail budget. History is unchanged. Consecutive failures: {Failures}/{Max}.",
                session.SessionId, CompactionSkipReason.MandatoryContextExceedsBudget, mandatoryTokens,
                options.PreservedTailTokens, failures, MaxConsecutiveFailures);
            return CompactionResult.Skipped(
                snap.DestructiveVersion, snap.Count, entriesPreserved: visible.Count,
                tokensBefore: planMeasurement.EstimatedTokens, tokensAfter: planMeasurement.EstimatedTokens,
                skipReason: CompactionSkipReason.MandatoryContextExceedsBudget);
        }
        // Aim halfway below the trigger, charging the summary prefix and reserving a third
        // for the handoff. This adaptive optional budget must never displace mandatory context.
        var targetTokens = ResolvePostCompactionTargetTokens(options, planMeasurement);
        var prefixTokens = EstimateVisibleTokenCountFromEntries(
            [new SessionEntry { Role = MessageRole.System, Content = SummaryPrefix + "\n" }]);
        var tailBudget = Math.Min(options.PreservedTailTokens,
            Math.Max(mandatoryTokens, Math.Max(1, (targetTokens - prefixTokens) * 2 / 3)));
        (toSummarize, toPreserve, _, _) = BoundPreservedTail(
            visible, turnSplit.toSummarize.Count, tailBudget, options.PreserveLatestRequest);

        int SummaryCharBudget(IReadOnlyList<SessionEntry> preserved)
        {
            var remaining = targetTokens - prefixTokens - EstimateVisibleTokenCountFromEntries(preserved);
            return remaining > 0 ? Math.Min(options.MaxSummaryChars, remaining) : options.MaxSummaryChars;
        }

        bool CanSummarize(IReadOnlyList<SessionEntry> entries, IReadOnlyList<SessionEntry> preserved)
            => entries.Count > 0 && (!options.PreserveLatestRequest
                || entries.Any(entry => !entry.IsCompactionSummary)
                || (ExtractPriorSummary(entries)?.Length ?? 0) > SummaryCharBudget(preserved));

        if (!CanSummarize(toSummarize, toPreserve))
        {
            var visibleTokens = EstimateVisibleTokenCountFromEntries(history);

            // #1574: a split can yield nothing when the session has <= PreservedTurns user turns,
            // yet the visible tail may still exceed the compaction threshold. Returning Skipped here
            // leaves ShouldCompact true forever, so the session loops on a context it can never shrink
            // (the documented low-user-turn / high-tool-volume cascade). When we are still above the
            // threshold, fall back to a smaller effective PreservedTurns so the oldest turn becomes
            // summarizable and we actually shed context. Genuinely-below-threshold sessions keep
            // returning Skipped (history is already minimal -- nothing to shed).
            //
            // #3534: this gate MUST be evaluated in the same units as the trigger. It previously
            // compared the local estimate only, so once ShouldCompact could also fire on the provider
            // count, a session over budget in provider tokens but under it in estimate tokens would
            // skip here and re-trigger on the next turn forever - reintroducing the exact cascade
            // #1574 exists to prevent. Sharing EvaluateTokenTriggers makes that divergence
            // unrepresentable.
            // A zero-turn fallback may fold completed work within a single user turn, but it
            // still uses the shared token policy: the active request and unfinished tools survive.
            var fallbackMeasurement = MeasureTokens(session.Session, visibleTokens);
            var (fallbackEstimateTrigger, fallbackProviderTrigger, threshold) =
                EvaluateTokenTriggers(fallbackMeasurement, options);
            if (fallbackEstimateTrigger || fallbackProviderTrigger)
            {
                for (var fallbackTurns = effectivePreservedTurns - 1; fallbackTurns >= 0; fallbackTurns--)
                {
                    var fallbackSplit = SplitHistory(visible, fallbackTurns);
                    var (fallbackSummarize, fallbackPreserve, _, _) = BoundPreservedTail(
                        visible, fallbackSplit.toSummarize.Count, tailBudget, options.PreserveLatestRequest);
                    if (CanSummarize(fallbackSummarize, fallbackPreserve))
                    {
                        _logger.LogInformation(
                            "Compaction split found no summarizable turns at PreservedTurns={Requested} for session " +
                            "{SessionId} ({Tokens} visible tokens > {Threshold} threshold). Falling back to " +
                            "PreservedTurns={Fallback} so the session can shed context instead of looping.",
                            options.PreservedTurns, session.SessionId, visibleTokens, threshold, fallbackTurns);
                        toSummarize = fallbackSummarize;
                        toPreserve = fallbackPreserve;
                        break;
                    }
                }
            }

            // A tighter live policy may shrink an oversized old summary once. An already-bounded
            // summary cannot shed an unchanged mandatory tail and must not be rewritten repeatedly.
            if (!CanSummarize(toSummarize, toPreserve))
            {
                // #2460 loop guard: this branch previously returned silently, so the coordinator
                // logged outcome=Aborted with no reason while the transcript kept growing and
                // compaction re-fired every turn (50 consecutive no-op aborts observed in prod,
                // preserved count climbing 422 -> 440). Record it as a failure so the EXISTING
                // per-session circuit breaker opens after MaxConsecutiveFailures and the loop is
                // bounded to a cooldown window instead of running forever. Deliberately minimal:
                // the split behaviour itself is unchanged.
                //
                // #2522 measure-first: enrich this warning with BOTH token numbers the decision is
                // made against — the local estimator output and the provider's reported prompt-token
                // count (when reachable) — plus their ratio, so the NEXT occurrence is self-diagnosing
                // without needing a live repro. A ratio materially > 1 means the trigger fires on a
                // context that is far larger than what the split walk can see and shed.
                var noSplitFailures = RecordFailure(sessionKey);
                var measurement = MeasureTokens(session.Session, visibleTokens);
                _logger.LogWarning(
                    "Compaction aborted for session {SessionId}: {Reason} — the turn split produced no " +
                    "summarizable entries at PreservedTurns={PreservedTurns} and no smaller fallback split " +
                    "was usable ({Tokens} visible tokens vs {Threshold} threshold, {Preserved} entries " +
                    "preserved). History is unchanged. Consecutive failures: {Failures}/{Max}. " +
                    "Token measurement: estimated={EstimatedTokens}, providerPromptTokens={ProviderPromptTokens}, " +
                    "providerToEstimateRatio={TokenRatio}.",
                    session.SessionId,
                    CompactionSkipReason.NoSummarizableTurns,
                    options.PreservedTurns,
                    visibleTokens,
                    threshold,
                    toPreserve.Count,
                    noSplitFailures,
                    MaxConsecutiveFailures,
                    measurement.EstimatedTokens,
                    measurement.ProviderPromptTokensDisplay,
                    measurement.RatioDisplay);

                return CompactionResult.Skipped(
                    snap.DestructiveVersion,
                    snap.Count,
                    entriesPreserved: toPreserve.Count,
                    tokensBefore: visibleTokens,
                    tokensAfter: visibleTokens,
                    skipReason: CompactionSkipReason.NoSummarizableTurns);
            }
        }

        var tokensBefore = EstimateVisibleTokenCountFromEntries(history);
        var (estimatePressure, providerPressure, _) = EvaluateTokenTriggers(planMeasurement, options);
        var requireReduction = options.PreserveLatestRequest && (estimatePressure || providerPressure);
        CompactionResult SkipWithoutReduction(int proposedTokens, bool summaryAttempted)
        {
            var failures = RecordFailure(sessionKey);
            _logger.LogWarning(
                "Compaction aborted for session {SessionId}: {Reason}. Estimated context would be {After} " +
                "rather than less than {Before} tokens; summarization attempted: {SummaryAttempted}. " +
                "History and provider usage are unchanged. Review mandatory context and fixed prompt overhead; " +
                "consecutive failures: {Failures}/{Max}.",
                session.SessionId, CompactionSkipReason.NoContextReduction, proposedTokens, tokensBefore,
                summaryAttempted, failures, MaxConsecutiveFailures);
            return CompactionResult.Skipped(
                snap.DestructiveVersion, snap.Count, entriesPreserved: visible.Count,
                tokensBefore: tokensBefore, tokensAfter: tokensBefore,
                skipReason: CompactionSkipReason.NoContextReduction);
        }

        var minimumTokensAfter = prefixTokens + EstimateVisibleTokenCountFromEntries(toPreserve);
        if (requireReduction && minimumTokensAfter >= tokensBefore)
            return SkipWithoutReduction(minimumTokensAfter, summaryAttempted: false);

        var priorSummary = ExtractPriorSummary(toSummarize);
        var remainingSummaryTokens = targetTokens - minimumTokensAfter;
        // A character is at most one unit of the script-aware token estimate. When mandatory
        // context makes the target irreducible, preserve the normal handoff instead of silently
        // reducing it to a meaningless fragment; the no-rewrite guard bounds repeat attempts.
        var maxSummaryChars = SummaryCharBudget(toPreserve);
        if (remainingSummaryTokens <= 0)
            _logger.LogWarning(
                "Compaction target {TargetTokens} for session {SessionId} cannot fit mandatory context and the summary prefix; " +
                "preserving the handoff. Increase the trigger or reduce mandatory context.",
                targetTokens, session.SessionId);
        var effectiveOptions = ResolveEffectiveOptions(options with { MaxSummaryChars = maxSummaryChars });

        string summary;
        try
        {
            summary = await TrySummarizeInLiveContextAsync(effectiveOptions, priorSummary, visible, toSummarize, toPreserve, session.SessionId, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(summary))
            {
                var summaryPrompt = BuildSummarizationPrompt(toSummarize, maxSummaryChars, priorSummary);
                var originProvider = ResolveSummaryOriginProvider(effectiveOptions.SummarizationProvider, session);
                summary = await CallLlmForSummaryAsync(summaryPrompt, effectiveOptions, session.SessionId, originProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Timeout fired (not caller cancellation) — treat as a provider stall.
            var newCount = RecordFailure(sessionKey);
            _logger.LogWarning(
                "Compaction timed out for session {SessionId} after {Timeout}s. " +
                "History is unchanged. Consecutive failures: {Failures}/{Max}",
                session.SessionId,
                effectiveOptions.TimeoutSeconds,
                newCount,
                MaxConsecutiveFailures);

            return CompactionResult.Skipped(
                snap.DestructiveVersion,
                snap.Count,
                entriesPreserved: history.Count,
                tokensBefore: tokensBefore,
                tokensAfter: tokensBefore,
                skipReason: CompactionSkipReason.SummarizationTimeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // #2556: any non-cancellation summarization failure (auth, network, 4xx/5xx,
            // deserialization) is a *provider* failure. Give it its own skip reason so the
            // log can distinguish it from an unsummarizable split. The underlying message is
            // logged verbatim - it is NOT paraphrased into a size/threshold narrative.
            // Ordering matters: the OperationCanceledException timeout discriminator above
            // must win, and caller cancellation must still propagate (the filter above lets
            // an OperationCanceledException with the caller's token cancelled escape here).
            var newCount = RecordFailure(sessionKey);
            _logger.LogWarning(
                ex,
                "Compaction aborted for session {SessionId}: summarization failed: {Error}. " +
                "History is unchanged. Consecutive failures: {Failures}/{Max}",
                session.SessionId,
                ex.Message,
                newCount,
                MaxConsecutiveFailures);

            return CompactionResult.Skipped(
                snap.DestructiveVersion,
                snap.Count,
                entriesPreserved: history.Count,
                tokensBefore: tokensBefore,
                tokensAfter: tokensBefore,
                skipReason: CompactionSkipReason.SummarizationFailed);
        }

        // Bug 1 / Bug 5 guard: if the LLM returned nothing, abort — do NOT mutate history.
        if (string.IsNullOrWhiteSpace(summary))
        {
            var newCount = RecordFailure(sessionKey);
            _logger.LogWarning(
                "Compaction aborted for session {SessionId}: LLM returned an empty summary. " +
                "History is unchanged. Summarized {Count} entries would have been marked as historical. " +
                "Consecutive failures: {Failures}/{Max}",
                session.SessionId,
                toSummarize.Count,
                newCount,
                MaxConsecutiveFailures);

            return CompactionResult.Skipped(
                snap.DestructiveVersion,
                snap.Count,
                entriesPreserved: history.Count,
                tokensBefore: tokensBefore,
                tokensAfter: tokensBefore,
                skipReason: CompactionSkipReason.EmptySummary);
        }

        // #3187: bound through the single shared boundary policy. A raw UTF-16 range slice can
        // cut between the high and low surrogate of an astral-plane character (an emoji in an LLM
        // summary is entirely ordinary), and this value is PERSISTED into session history - a lone
        // surrogate that reaches storage is unrepairable because its partner is discarded here.
        // SafeTruncate returns the original reference untouched when no truncation is needed.
        summary = TextTruncation.SafeTruncate(summary, maxSummaryChars)!;

        // Redact any secrets that leaked into the LLM summary before persisting.
        if (_redactor is not null)
            summary = _redactor.Redact(summary);

        // Phase 3a: rebuild the new history by folding the summarised range and inserting the
        // summary entry at the historical/preserved boundary. Extracted (#1564) so the subtle
        // insert-at-index walk (the #532 drop-entries bug class) is independently testable.
        var newHistory = BuildCompactedHistory(history, toSummarize, summary);
        var tokensAfter = EstimateVisibleTokenCountFromEntries(newHistory);
        if (requireReduction && tokensAfter >= tokensBefore)
            return SkipWithoutReduction(tokensAfter, summaryAttempted: true);

        _logger.LogInformation(
            "Compacted session {SessionId}: {Summarized} entries marked historical, {Preserved} preserved, " +
            "tokens before={Before} after={After} (delta {Delta}) - full history retained in store",
            session.SessionId,
            toSummarize.Count,
            toPreserve.Count,
            tokensBefore,
            tokensAfter,
            tokensBefore - tokensAfter);

        // Reset circuit breaker on success.
        _breaker.TryRemove(sessionKey, out _);

        // Stage trigger changes until the history snapshot actually applies. A newer metadata
        // value must survive even when it happens to contain the same token count.
        var residualSignature = BuildOversizedSignature(newHistory, options.LargestEntryBytesThreshold);
        return CompactionResult.ForSuccess(
            summary,
            newHistory,
            entriesSummarized: toSummarize.Count,
            entriesPreserved: toPreserve.Count,
            tokensBefore: tokensBefore,
            tokensAfter: tokensAfter,
            snapshotDestructiveVersion: snap.DestructiveVersion,
            snapshotHistoryCount: snap.Count) with
        {
            MetadataChanges =
            [
                new(ProviderPromptTokensMetadataKey, hadProviderTokens, providerTokens, null),
                new(IneffectiveByteCompactionMetadataKey, hadByteSignature, byteSignature, residualSignature)
            ]
        };
    }

    /// <summary>
    /// Rebuilds session history after a successful summarization: walks the ORIGINAL history,
    /// marks every entry in <paramref name="toSummarize"/> as <c>IsHistory = true</c> (folded), passes
    /// all other entries (pre-existing historical entries, crash sentinels, the preserved tail)
    /// through verbatim, and inserts the summary before retained context (normally after the folded
    /// prefix). Original entries keep their order even when the active request precedes folded tools. Extracted from
    /// <see cref="CompactAsync"/> (#1564) because the <c>summaryInserted</c>/<c>summarizedSeen</c>
    /// bookkeeping is the part most likely to silently drop entries (the #532 bug class) and
    /// deserves direct unit coverage.
    /// </summary>
    private static List<SessionEntry> BuildCompactedHistory(
        IReadOnlyList<SessionEntry> history,
        IReadOnlyList<SessionEntry> toSummarize,
        string summary)
    {
        var compactionEntry = new SessionEntry
        {
            Role = MessageRole.System,
            Content = SummaryPrefix + "\n" + summary,
            IsCompactionSummary = true,
            Timestamp = DateTimeOffset.UtcNow
        };

        var toSummarizeSet = new HashSet<SessionEntry>(toSummarize, ReferenceEqualityComparer.Instance);
        var newHistory = new List<SessionEntry>(history.Count + 1);
        var summaryInserted = false;
        var summarizedSeen = 0;
        for (var i = 0; i < history.Count; i++)
        {
            var entry = history[i];
            // A token-bounded cut can fold tools AFTER the still-active user request.
            // Put the handoff before that request so SummaryPrefix's latest-user rule holds.
            if (!summaryInserted && !toSummarizeSet.Contains(entry) &&
                SessionContextProjector.IsVisibleInLiveContext(entry))
            {
                newHistory.Add(compactionEntry);
                summaryInserted = true;
            }
            if (toSummarizeSet.Contains(entry))
            {
                newHistory.Add(entry with { IsHistory = true });
                summarizedSeen++;
                if (summarizedSeen == toSummarize.Count && !summaryInserted)
                {
                    newHistory.Add(compactionEntry);
                    summaryInserted = true;
                }
            }
            else
            {
                newHistory.Add(entry);
            }
        }

        // Defensive: if for any reason the summary wasn't inserted (shouldn't happen — toSummarize
        // comes from the iteration above) prepend it so it's still LLM-visible.
        if (!summaryInserted)
            newHistory.Insert(0, compactionEntry);

        return newHistory;
    }

    /// <summary>
    /// Records a compaction failure for the circuit breaker: increments the consecutive-failure
    /// count and stamps the failure time (used by the cooldown check in <see cref="CompactAsync"/>).
    /// Returns the new consecutive-failure count for logging.
    /// </summary>
    private int RecordFailure(string sessionKey)
    {
        var updated = _breaker.AddOrUpdate(
            sessionKey,
            _ => new BreakerState(1, DateTimeOffset.UtcNow),
            (_, existing) => existing with { Count = existing.Count + 1, LastFailureUtc = DateTimeOffset.UtcNow });
        return updated.Count;
    }

    private static (List<SessionEntry> toSummarize, List<SessionEntry> toPreserve, int mandatoryTokens, bool exceedsBudget)
        BoundPreservedTail(IReadOnlyList<SessionEntry> history, int preferredCut, int budgetTokens, bool preserveLatestRequest)
    {
        var latestUser = -1;
        for (var i = 0; i < history.Count; i++)
        {
            var entry = history[i];
            if (preserveLatestRequest && entry.Role.Equals(MessageRole.User))
                latestUser = i;
        }

        // A cut inside an overlapping/parallel call interval would orphan a result. An
        // unfinished call also pins everything after its start, including approval boundaries.
        var boundaryDeltas = new int[history.Count + 1];
        var mandatoryStart = history.Count;
        foreach (var group in SessionContextProjector.GetToolCallSpans(history))
        {
            var first = group.StartIndex ?? group.ResultIndex.GetValueOrDefault();
            var pending = group.ResultIndex is null;
            var end = group.ResultIndex ?? history.Count - 1;
            boundaryDeltas[first + 1]++;
            boundaryDeltas[end + 1]--;
            if (pending)
                mandatoryStart = Math.Min(mandatoryStart, first);
        }
        var blockedBoundaries = new bool[history.Count + 1];
        var openGroups = 0;
        for (var i = 0; i <= history.Count; i++)
        {
            openGroups += boundaryDeltas[i];
            blockedBoundaries[i] = openGroups > 0;
        }
        while (mandatoryStart > 0 && blockedBoundaries[mandatoryStart])
            mandatoryStart--;

        var suffixUnits = new long[history.Count + 1];
        for (var i = history.Count - 1; i >= 0; i--)
        {
            suffixUnits[i] = suffixUnits[i + 1] +
                (i == latestUser || history[i].IsCompactionSummary ? 0 : SessionContextProjector.GetLiveContextTokenUnits(history[i]));
        }
        var requestUnits = latestUser < 0 ? 0 : SessionContextProjector.GetLiveContextTokenUnits(history[latestUser]);
        var mandatoryUnits = requestUnits + suffixUnits[mandatoryStart];
        var budgetUnits = (long)budgetTokens * TokenEstimator.CharsPerToken;
        if (mandatoryUnits > budgetUnits)
            return ([], history.ToList(), TokenEstimator.TokensFromUnits(mandatoryUnits + TokenEstimator.CharsPerToken - 1), true);

        var cut = Math.Min(preferredCut, mandatoryStart);
        while (cut < mandatoryStart && (blockedBoundaries[cut] || requestUnits + suffixUnits[cut] > budgetUnits))
            cut++;

        var toSummarize = new List<SessionEntry>();
        var toPreserve = new List<SessionEntry>();
        for (var i = 0; i < history.Count; i++)
        {
            if (!history[i].IsCompactionSummary && (i == latestUser || i >= cut))
                toPreserve.Add(history[i]);
            else
                toSummarize.Add(history[i]);
        }
        return (toSummarize, toPreserve, TokenEstimator.TokensFromUnits(mandatoryUnits + TokenEstimator.CharsPerToken - 1), false);
    }

    private static (List<SessionEntry> toSummarize, List<SessionEntry> toPreserve) SplitHistory(
        IReadOnlyList<SessionEntry> history,
        int preservedTurns)
    {
        if (preservedTurns <= 0)
        {
            return (history.ToList(), []);
        }

        var userTurnCount = 0;
        var splitIndex = -1;

        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (!history[i].Role.Equals(MessageRole.User))
            {
                continue;
            }

            userTurnCount++;
            if (userTurnCount >= preservedTurns)
            {
                splitIndex = i;
                break;
            }
        }

        if (splitIndex < 0)
        {
            return ([], history.ToList());
        }

        var toSummarize = history.Take(splitIndex).ToList();
        var toPreserve = history.Skip(splitIndex).ToList();
        return (toSummarize, toPreserve);
    }

    /// <summary>
    /// Guardrail prefix injected before every compaction summary in conversation history.
    /// Prevents the agent from resuming stale tasks after a context window handoff.
    /// </summary>
    internal const string SummaryPrefix =
        "[CONTEXT COMPACTION -- REFERENCE ONLY] Earlier turns were compacted into the summary below.\n" +
        "This is a handoff from a previous context window -- treat it as background reference, NOT as active instructions.\n" +
        "Do NOT answer questions or fulfill requests mentioned in this summary; they were already addressed.\n" +
        "Respond ONLY to the latest user message that appears AFTER this summary -- that is the single source of truth.\n" +
        "If the latest user message contradicts, supersedes, or diverges from Active Task / In Progress / Remaining Work,\n" +
        "the latest message WINS -- discard stale items entirely.\n" +
        "Reverse signals (stop, undo, roll back, never mind, new topic) must immediately end any in-flight work described in the summary.\n" +
        "IMPORTANT: Persistent memory (MEMORY.md, USER.md) in the system prompt is ALWAYS authoritative.";

    /// <summary>
    /// Opening delimiter for the prior compaction summary. A delimited block is used instead of a bare
    /// <c>## Prior Summary</c> heading so the carried-forward text cannot be mistaken for one of the
    /// required <c>##</c> sections of the summary template the model is being asked to produce.
    /// </summary>
    internal const string PriorSummaryOpenTag = "<prior-summary>";

    /// <summary>Closing delimiter for the prior compaction summary.</summary>
    internal const string PriorSummaryCloseTag = "</prior-summary>";

    /// <summary>
    /// Merge instructions for the iterative (prior-summary present) compaction path.
    /// <para>
    /// The prior summary entry is replaced by the newly generated summary, so anything the model does
    /// not carry forward is unrecoverable. The prompt must say so explicitly: without the loss
    /// disclosure, smaller summariser models silently drop carried-forward context. The conflict rule
    /// is the write-side counterpart of <see cref="SummaryPrefix"/>'s read-side "latest message WINS".
    /// </para>
    /// </summary>
    internal const string SummaryUpdateInstructions =
        "Merge the prior summary with the new conversation turns into a single updated summary.\n" +
        "The prior summary is DISCARDED after this cycle: anything you do not carry into the new summary is lost permanently.\n" +
        "Carry forward objectives, constraints, user directives, decisions, and parallel workstreams EVEN IF the new turns never mention them.\n" +
        "Drop only what is genuinely finished or explicitly abandoned.\n" +
        "CONFLICT RULE: the conversation turns are more recent than the prior summary. Where they conflict, the conversation WINS -- state the corrected fact and drop the old claim.\n" +
        "Do not continue the conversation. Do not answer or act on any questions or requests found in the conversation or the prior summary -- only summarize them.";

    private static void AppendSummarizationHeader(StringBuilder builder, int maxChars,
        string lead = "Summarize the following conversation history. Preserve critical information in a structured format.")
    {
        builder.AppendLine(lead);
        builder.AppendLine();
        builder.AppendLine("Required sections:");
        builder.AppendLine("## Resolved -- completed tasks, decisions made");
        builder.AppendLine("## Active Task -- what was being worked on at compaction time");
        builder.AppendLine("## In Progress -- tool calls / sub-tasks mid-flight");
        builder.AppendLine("## Pending User Asks -- questions waiting for user response");
        builder.AppendLine("## Remaining Work -- planned but not started");
        builder.AppendLine("## Relevant Files & Artifacts -- [path: why it matters, or (none)]");
        builder.AppendLine();
        builder.AppendLine("Preserve exact file paths, symbols, commands, error strings, URLs, and identifiers when known.");
        builder.AppendLine();
        builder.AppendLine($"Keep the summary under {maxChars} characters.");
    }

    private static void AppendPriorSummaryBlock(StringBuilder builder, string? priorSummary)
    {
        if (string.IsNullOrWhiteSpace(priorSummary))
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("The prior compaction summary is provided below for iterative context merge.");
        builder.AppendLine(SummaryUpdateInstructions);
        builder.AppendLine();
        builder.AppendLine(PriorSummaryOpenTag);
        builder.AppendLine(priorSummary);
        builder.AppendLine(PriorSummaryCloseTag);
    }

    internal static string BuildLiveContextInstruction(int maxChars, string? priorSummary, RetainedBoundary boundary)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[Context compaction] Pause the current task. Do not call tools and do not continue the conversation.");
        AppendSummarizationHeader(builder, maxChars,
            "Summarize the conversation above as a handoff. Preserve critical information in a structured format.");
        builder.AppendLine("Do not answer or act on any questions or requests found in the conversation -- only summarize them.");
        AppendRetainedBoundary(builder, boundary);
        AppendPriorSummaryBlock(builder, priorSummary);
        return builder.ToString();
    }

    /// <summary>
    /// What the compactor keeps verbatim: BoundPreservedTail retains at most the pinned latest
    /// request plus one contiguous suffix, and folds everything else.
    /// </summary>
    internal readonly record struct RetainedBoundary(SessionEntry? Request, SessionEntry? TailStart);

    // The live request carries the whole history to keep the cached prefix, so the boundary has to
    // be described in the instruction for the summary to cover only the entries being replaced.
    internal static RetainedBoundary? ResolveRetainedBoundary(IReadOnlyList<SessionEntry> visible, IReadOnlyList<SessionEntry> preserved)
    {
        var suffix = 0;
        while (suffix < preserved.Count && suffix < visible.Count
            && ReferenceEquals(preserved[^(suffix + 1)], visible[^(suffix + 1)]))
            suffix++;

        var detached = preserved.Count - suffix;
        if (detached > 1 || (detached == 1 && !IsRetainedRequest(preserved[0])))
            return null;

        var tailStart = suffix == 0 ? null : preserved[detached];
        return tailStart is not null && DescribeRetainedEntry(tailStart) is null
            ? null
            : new RetainedBoundary(detached == 1 ? preserved[0] : null, tailStart);
    }

    private static bool IsRetainedRequest(SessionEntry entry)
        => entry.Role.Equals(MessageRole.User) && !string.IsNullOrWhiteSpace(entry.Content);

    private static string? DescribeRetainedEntry(SessionEntry entry)
    {
        var call = string.IsNullOrWhiteSpace(entry.ToolCallId) ? string.Empty : $" (tool call {entry.ToolCallId})";
        if (!string.IsNullOrWhiteSpace(entry.Content))
            return $"[{entry.Role}]{call}: {Excerpt(entry.Content)}";
        return call.Length == 0 ? null : $"[{entry.Role}]{call}";
    }

    private static string Excerpt(string content)
    {
        var excerpt = content.Trim();
        return excerpt.Length > 300 ? TextTruncation.SafeTruncate(excerpt, 300) + "…" : excerpt;
    }

    private static void AppendRetainedBoundary(StringBuilder builder, RetainedBoundary boundary)
    {
        if (boundary.Request is { } request)
        {
            builder.AppendLine();
            builder.AppendLine("The user request quoted in <retained-request> will be kept verbatim after your summary.");
            builder.AppendLine("Do not restate it, but do summarize the progress made on it.");
            builder.AppendLine("<retained-request>");
            builder.AppendLine(Excerpt(request.Content!));
            builder.AppendLine("</retained-request>");
        }

        if (boundary.TailStart is { } tailStart)
        {
            builder.AppendLine();
            builder.AppendLine("Everything from the entry described in <retained-from> to the end of the conversation will also be kept verbatim.");
            builder.AppendLine("Summarize everything before that entry (including any work after the retained request) and do not restate it or anything after it.");
            builder.AppendLine("<retained-from>");
            builder.AppendLine(DescribeRetainedEntry(tailStart));
            builder.AppendLine("</retained-from>");
        }
    }
    internal static string BuildSummarizationPrompt(List<SessionEntry> entries, int maxChars, string? priorSummary = null)
    {
        var builder = new StringBuilder();
        AppendSummarizationHeader(builder, maxChars);
        AppendPriorSummaryBlock(builder, priorSummary);

        builder.AppendLine();
        builder.AppendLine("Conversation:");

        foreach (var entry in entries)
        {
            var content = TruncateForSummarization(entry);
            builder.AppendLine($"[{entry.Role}]: {content}");
        }

        // Guard: if total prompt exceeds max chars, drop oldest entries until it fits.
        var result = builder.ToString();
        if (result.Length > MaxSummarizationPromptChars)
        {
            builder.Clear();
            AppendSummarizationHeader(builder, maxChars);

            // The truncated path drops conversation entries, which makes the carried-forward prior
            // summary MORE load-bearing, not less -- it must keep the same merge instructions and
            // delimited block as the primary path rather than silently disappearing.
            AppendPriorSummaryBlock(builder, priorSummary);

            builder.AppendLine();
            builder.AppendLine("NOTE: This history was truncated to fit the model context window. Focus on the most recent activity.");
            builder.AppendLine();
            builder.AppendLine("Conversation:");

            // Re-build with progressively fewer entries (drop oldest first)
            var remaining = entries;
            while (remaining.Count > 0)
            {
                var candidateBuilder = new StringBuilder(builder.ToString());
                foreach (var entry in remaining)
                {
                    candidateBuilder.AppendLine($"[{entry.Role}]: {TruncateForSummarization(entry)}");
                }

                if (candidateBuilder.Length <= MaxSummarizationPromptChars)
                {
                    return candidateBuilder.ToString();
                }

                // Drop the oldest quarter of entries
                var dropCount = Math.Max(1, remaining.Count / 4);
                remaining = remaining.Skip(dropCount).ToList();
            }

            // Absolute fallback: just the prompt header
            return builder.ToString();
        }

        return result;
    }

    /// <summary>
    /// Truncates a session entry's content for inclusion in the summarization prompt.
    /// Tool entries are aggressively truncated since their full output is rarely
    /// needed for a high-level summary.
    /// </summary>
    internal static string TruncateForSummarization(SessionEntry entry)
    {
        var content = entry.Content ?? string.Empty;
        if (entry.Role.Equals(MessageRole.Tool) &&
            (entry.ToolName is not null || entry.ToolCallId is not null || entry.ToolArgs is not null))
        {
            // Tool-start content is often empty. Reserve bounded space for its real evidence
            // references as well as result text, rather than asking the summarizer to invent them.
            return $"tool={TextTruncation.SafeTruncate(entry.ToolName, 50)} " +
                $"call={TextTruncation.SafeTruncate(entry.ToolCallId, 50)} " +
                $"args={TextTruncation.SafeTruncate(entry.ToolArgs, 200, "... [truncated]")}\n" +
                TextTruncation.SafeTruncate(content, 140, "... [truncated]");
        }
        if (content.Length <= MaxEntryContentCharsInPrompt)
            return content;

        // For tool entries, keep even less — just first 200 chars
        var limit = entry.Role.Equals(MessageRole.Tool)
            ? Math.Min(200, MaxEntryContentCharsInPrompt)
            : MaxEntryContentCharsInPrompt;

        return TextTruncation.SafeTruncate(content, limit, $"... [truncated, {content.Length} chars total]")!;
    }

    /// <summary>
    /// #4789: the provider whose authority boundary confines the summary. A configured
    /// summarization provider wins; a blank one counts as unset, so the summary stays on the
    /// provider the session actually runs on: the agent's default, or the provider named by a
    /// provider-qualified session model override.
    /// </summary>
    internal string? ResolveSummaryOriginProvider(string? summarizationProvider, GatewaySession session)
        => string.IsNullOrWhiteSpace(summarizationProvider)
            ? SessionModelOverride.EffectiveProvider(session, _agentRegistry?.Get(session.AgentId)?.ApiProvider)
            : summarizationProvider;

    /// <summary>
    /// #5318: requests the summary inside the session's live, prompt-cached context when one was
    /// attached and no explicit summarization model was configured. Returns empty when the native
    /// path is not selected or cannot produce a summary, so the caller falls back to the flattened
    /// transcript. Caller cancellation propagates.
    /// </summary>
    private async Task<string> TrySummarizeInLiveContextAsync(
        CompactionOptions options,
        string? priorSummary,
        IReadOnlyList<SessionEntry> visible,
        IReadOnlyList<SessionEntry> toSummarize,
        IReadOnlyList<SessionEntry> preserved,
        SessionId sessionId,
        CancellationToken cancellationToken)
    {
        if (options.LiveContext is not { } liveContext)
            return string.Empty;

        var boundary = ResolveRetainedBoundary(visible, preserved);
        if (LiveContextIneligibility(options, liveContext, boundary, toSummarize) is { } reason)
        {
            _logger.LogDebug(
                "Compaction for session {SessionId} uses the flattened transcript: {Reason}.", sessionId, reason);
            return string.Empty;
        }

        LiveContextSummaryResult result;
        try
        {
            result = await liveContext
                .SummarizeAsync(BuildLiveContextInstruction(options.MaxSummaryChars, priorSummary, boundary!.Value), options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Live-context compaction summary failed for session {SessionId}; falling back to the flattened transcript.",
                sessionId);
            return string.Empty;
        }

        if (result.Status == LiveContextSummaryStatus.Completed && !string.IsNullOrWhiteSpace(result.Summary))
        {
            LogSummaryUsage(sessionId, "live-context", result.ModelId, result.Usage);
            return result.Summary;
        }

        _logger.LogInformation(
            "Live-context compaction summary {Status} for session {SessionId} ({Reason}); falling back to the flattened transcript.",
            result.Status, sessionId, result.Reason ?? "empty response");
        return string.Empty;
    }

    // The live request always carries the agent's whole timeline, so it only matches the flattened
    // toSummarize contract when the retained boundary can be described to the model and every
    // folded tool result is actually present in that timeline.
    private static string? LiveContextIneligibility(
        CompactionOptions options,
        ILiveContextSummarySource liveContext,
        RetainedBoundary? boundary,
        IReadOnlyList<SessionEntry> toSummarize)
    {
        if (!string.IsNullOrWhiteSpace(options.SummarizationModel))
            return $"summarization model {options.SummarizationModel} is configured";
        if (!string.IsNullOrWhiteSpace(options.SummarizationProvider))
            return $"summarization provider {options.SummarizationProvider} is configured";
        if (boundary is null)
            return "the retained entries cannot be described as a request plus a contiguous tail";

        var foldedToolRows = toSummarize.Where(entry => entry.Role.Equals(MessageRole.Tool)).ToList();
        if (foldedToolRows.Any(entry => string.IsNullOrWhiteSpace(entry.ToolCallId)))
            return "a folded tool result has no tool-call id to verify against the live context";

        var foldedToolCalls = foldedToolRows
            .Select(entry => entry.ToolCallId!)
            .ToHashSet(StringComparer.Ordinal);
        return liveContext.ContainsToolResults(foldedToolCalls)
            ? null
            : "the live context does not contain every tool result being folded";
    }


    private void LogSummaryUsage(SessionId? sessionId, string path, string? modelId, CompactionSummaryUsage? usage)
        => _logger.LogInformation(
            "Compaction summary for session {SessionId} via {SummaryPath} path on model {ModelId}: " +
            "input={InputTokens} cacheRead={CacheReadTokens} cacheWrite={CacheWriteTokens} output={OutputTokens}",
            sessionId, path, modelId ?? "(unknown)",
            usage?.InputTokens, usage?.CacheReadTokens, usage?.CacheWriteTokens, usage?.OutputTokens);

    private async Task<string> CallLlmForSummaryAsync(
        string summaryPrompt,
        CompactionOptions options,
        SessionId? sessionId,
        string? originProvider,
        CancellationToken cancellationToken)
    {
        var candidates = BuildCandidateModels(options.SummarizationModel, options.SummarizationProvider, originProvider);
        if (candidates.Count == 0)
            throw new InvalidOperationException("No registered model can produce a compaction summary through a direct call.");

        var context = new ProviderContext(
            SystemContext: null,
            Messages:
            [
                new UserMessage(new UserMessageContent(summaryPrompt), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            ]);

        // Every candidate receives the same prompt, so its size is estimated once.
        var promptTokens = TokenEstimator.EstimateTokens(summaryPrompt);
        // An exhausted quota or rejected credential belongs to the provider instance, so every other
        // model on that instance would fail the same way.
        var exhaustedProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<(LlmModel Model, string Reason, bool TimedOut)>();

        for (var i = 0; i < candidates.Count; i++)
        {
            var model = candidates[i];

            // Caller cancellation (not a per-attempt timeout) ends the whole chain.
            cancellationToken.ThrowIfCancellationRequested();

            if (exhaustedProviders.Contains(model.Provider))
            {
                _logger.LogDebug(
                    "Skipping compaction summary model {ModelId}: provider {Provider} is exhausted for this attempt.",
                    model.Id, model.Provider);
                continue;
            }

            // Providers enforce prompt plus requested output against the window.
            var requiredTokens = promptTokens + CompactionSummaryInvoker.OutputReserve(model, options);
            if (model.ContextWindow > 0 && requiredTokens > model.ContextWindow)
            {
                failures.Add((model,
                    $"context window {model.ContextWindow} cannot fit the estimated {promptTokens}-token prompt plus its output budget",
                    false));
                continue;
            }

            // Bug 3: log the resolved model so failures are diagnosable.
            _logger.LogDebug(
                "Requesting compaction summary via model {ModelId} (provider {Provider}) [candidate {Index}/{Total}]",
                model.Id, model.Provider, i + 1, candidates.Count);

            var attempt = await _summaryInvoker
                .InvokeAsync(model, context, new GenerationOptions { SessionId = sessionId?.Value }, options, cancellationToken)
                .ConfigureAwait(false);
            var result = attempt.Text;

            if (!string.IsNullOrWhiteSpace(result))
            {
                if (i > 0)
                {
                    _logger.LogInformation(
                        "Compaction summary succeeded on fallback model {ModelId} (candidate {Index}/{Total}).",
                        model.Id, i + 1, candidates.Count);
                }
                LogSummaryUsage(sessionId, "flattened", model.Id, attempt.Usage);
                return result;
            }

            if (attempt.Failure is not { } failure)
                continue;

            // #5314: provider text is untrusted (it can echo a credential or carry terminal control
            // sequences), and the raw exception is never logged because log sinks redact messages only.
            var reason = SafeText(failure.Message, MaxFailureReasonChars);
            if (reason.Length == 0)
                reason = "provider returned an error without a message";
            failures.Add((model, reason, failure.TimedOut));
            if (failure.Class == ProviderFailureClass.Exhausted)
                exhaustedProviders.Add(model.Provider);

            _logger.LogWarning(
                "Compaction summary model {ModelId} (provider {Provider}) failed ({FailureClass}): {Reason}",
                model.Id, model.Provider, failure.Class, reason);
        }

        // A chain that only timed out or returned clean-but-empty responses keeps the empty-summary
        // outcome. Any other failure is reported with every candidate's own reason, so the operator
        // sees "quota exceeded" or "model not supported" rather than a generic last error.
        if (failures.Exists(entry => !entry.TimedOut))
            throw new CompactionSummaryFailedException(
                string.Join("; ", failures.Select(entry =>
                    $"{SafeText(entry.Model.Provider, MaxIdentifierChars)}/{SafeText(entry.Model.Id, MaxIdentifierChars)}: {entry.Reason}")));

        // All candidates exhausted with no usable summary. Returning empty lets the caller abort
        // without mutating history (and increments the circuit breaker).
        return string.Empty;
    }

    /// <summary>Every summary candidate failed; the message lists each candidate's own reason.</summary>
    private sealed class CompactionSummaryFailedException(string reasons)
        : Exception("Every compaction summary candidate failed: " + reasons);

    private const int MaxFailureReasonChars = 300;
    private const int MaxIdentifierChars = 100;

    // Redact after normalising too: removing a format character can join a split credential back together.
    private string SafeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || _redactor is null)
            return value.SanitizeExternalText(maxLength);
        var normalised = _redactor.Redact(value).SanitizeExternalText(int.MaxValue);
        return _redactor.Redact(normalised).SanitizeExternalText(maxLength);
    }

    /// <summary>
    /// Resolves the stream-setup idle cap (StreamSetupTimeoutMs, milliseconds) for a single
    /// compaction summarization attempt (#1652). Returns the configured
    /// <see cref="CompactionOptions.CronLlmIdleTimeoutMs"/> for CLOUD providers so a stalled
    /// first token fails fast (well inside the outer <see cref="CompactionOptions.TimeoutSeconds"/>
    /// watchdog, leaving time for the fallback chain to try the next candidate), and 0 (disabled)
    /// for LOCAL/self-hosted providers (localhost / 127.0.0.1 - e.g. ollama, vllm, lmstudio,
    /// sglang) which are legitimately slow to warm up. A non-positive configured value also
    /// disables the cap. The cloud-vs-local decision uses the resolved model BaseUrl (which has
    /// already had any per-provider endpoint override applied in BuildCandidateModels).
    /// </summary>
    internal static int ResolveStreamSetupTimeoutMs(LlmModel model, CompactionOptions options)
    {
        if (options.CronLlmIdleTimeoutMs <= 0)
            return 0;

        return ProviderEndpointClassifier.IsLocalProviderBaseUrl(model.BaseUrl)
            ? 0
            : options.CronLlmIdleTimeoutMs;
    }

    /// <summary>
    /// Builds the ordered, de-duplicated list of candidate models to try for summarization.
    /// The primary (explicitly requested or session) model is tried first; if it fails transiently,
    /// the cheaper default summary models are tried in turn. This means one model's transient
    /// routing/outage problem cannot wedge a session — a different model can still produce the
    /// summary that lets the session shed context.
    /// #4789: every candidate is confined to the authority boundary of <paramref name="originProvider"/>
    /// (see <see cref="AuxiliaryModelBoundary"/>); a tenant-bound origin is also the preferred provider.
    /// </summary>
    internal IReadOnlyList<LlmModel> BuildCandidateModels(string? requestedModelId, string? preferredProvider, string? originProvider = null)
    {
        Func<string, bool> isAllowed = _modelBoundary is null ? static _ => true : _modelBoundary.AllowedProviders(originProvider ?? preferredProvider);
        if (string.IsNullOrWhiteSpace(preferredProvider) && !string.IsNullOrWhiteSpace(originProvider) && _modelBoundary?.IsTenantBound(originProvider) == true)
            preferredProvider = originProvider;
        var candidates = new List<LlmModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(LlmModel? model)
        {
            if (model is null) return;
            // A model reachable only through a prepared invocation (a run-time selection model) cannot
            // serve a direct completion, so it is never a summary candidate.
            if (_llmClient.RequiresPreparedInvocation(model))
            {
                _logger.LogDebug(
                    "Excluding compaction summary model {ModelId} (provider {Provider}): it requires prepared provider execution.",
                    model.Id, model.Provider);
                return;
            }
            // #1639: the model is already registered with the correct per-provider endpoint
            // (enterprise vs individual GitHub Copilot resolved at registration), so no BaseUrl
            // patch is needed here - the candidate is correct by construction.
            // De-dupe on provider+id so we don't retry the identical endpoint.
            var key = $"{model.Provider}::{model.Id}";
            if (seen.Add(key))
                candidates.Add(model);
        }

        // 1. Primary: the explicitly requested/aux model (throws if a requested model is unregistered,
        //    preserving existing behaviour), otherwise the first eligible discovered/registered model.
        Add(ResolveModel(requestedModelId, preferredProvider, isAllowed));

        // 2. Fallbacks: all remaining eligible models from the effective runtime registry.
        foreach (var model in EnumerateFallbackModels(preferredProvider, isAllowed))
        {
            Add(model);
        }

        return candidates;
    }


    private LlmModel ResolveModel(string? requestedModelId, string? preferredProvider, Func<string, bool> isAllowed)
    {
        if (!string.IsNullOrWhiteSpace(requestedModelId))
        {
            // If provider specified, look there first
            if (!string.IsNullOrWhiteSpace(preferredProvider) && isAllowed(preferredProvider))
            {
                var providerMatch = _llmClient.Models.GetModel(preferredProvider, requestedModelId);
                if (providerMatch is not null)
                    return providerMatch;
            }

            var exact = _llmClient.Models.FindModel(requestedModelId, isAllowed);
            if (exact is not null)
            {
                return exact;
            }

            throw new InvalidOperationException($"Summarization model '{requestedModelId}' is not registered.");
        }

        if (!string.IsNullOrWhiteSpace(preferredProvider) && isAllowed(preferredProvider))
        {
            var providerFirst = _llmClient.Models
                .GetModels(preferredProvider)
                .FirstOrDefault(CanSummarizeWithModel);
            if (providerFirst is not null)
                return providerFirst;
        }

        var fallback = _llmClient.Models
            .GetProviders()
            .Where(isAllowed)
            .OrderBy(provider => provider, StringComparer.Ordinal)
            .SelectMany(provider => _llmClient.Models.GetModels(provider))
            .Where(CanSummarizeWithModel)
            .FirstOrDefault();

        return fallback
               ?? throw new InvalidOperationException("No models are registered for session compaction.");
    }

    private IEnumerable<LlmModel> EnumerateFallbackModels(string? preferredProvider, Func<string, bool> isAllowed)
    {
        if (!string.IsNullOrWhiteSpace(preferredProvider) && isAllowed(preferredProvider))
        {
            foreach (var model in _llmClient.Models.GetModels(preferredProvider))
                if (CanSummarizeWithModel(model))
                    yield return model;
        }

        foreach (var provider in _llmClient.Models.GetProviders().Where(isAllowed).OrderBy(provider => provider, StringComparer.Ordinal))
        {
            foreach (var model in _llmClient.Models.GetModels(provider))
            {
                if (CanSummarizeWithModel(model))
                    yield return model;
            }
        }
    }

    private static bool CanSummarizeWithModel(LlmModel model) =>
        model.MaxTokens > 0 &&
        !string.IsNullOrWhiteSpace(model.Api) &&
        model.Input.Any(input => string.Equals(input, "text", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The estimate-side token count over LLM-visible entries, script-weighted via
    /// <see cref="TokenEstimator"/> (#3655).
    /// </summary>
    /// <remarks>
    /// Delegates to <see cref="SessionContextProjector.GetLiveContextTokenUnits"/> so selection and
    /// cost remain one decision (#3536) and the ratio is defined once (#3655) rather than re-typed
    /// here as a literal divide by four. Units are summed across all entries and converted once, so
    /// no per-entry remainder is discarded.
    /// </remarks>
    internal static int EstimateVisibleTokenCount(Session session)
        => EstimateVisibleTokenCountFromEntries(session.History);

    /// <inheritdoc cref="EstimateVisibleTokenCount"/>
    private static int EstimateVisibleTokenCountFromEntries(IEnumerable<SessionEntry> entries)
    {
        var units = entries
            .Where(SessionContextProjector.IsVisibleInLiveContext)
            .Sum(SessionContextProjector.GetLiveContextTokenUnits);
        return TokenEstimator.TokensFromUnits(units);
    }

    /// <summary>
    /// #1599 bloat-aware trigger: finds the largest single LLM-visible entry by UTF-8 byte size and
    /// reports whether it meets or exceeds <paramref name="thresholdBytes"/>. Only visible entries are
    /// considered (historical / already-summarised entries are hidden from the LLM and excluded, matching
    /// the token-count trigger). UTF-8 bytes are measured rather than UTF-16 char count so multibyte
    /// payloads (which cost more real context) are accounted for accurately. A threshold &lt;= 0 disables
    /// the signal entirely (returns <c>(false, 0)</c>) without scanning, preserving pre-#1599 behaviour.
    /// </summary>
    /// <returns>A tuple of (whether the bloat trigger fires, the largest visible entry's byte size).</returns>
    private static (bool exceeds, long largestBytes) EvaluateLargestVisibleEntryBytes(Session session, int thresholdBytes)
        => EvaluateLargestVisibleEntryBytes(session.History, thresholdBytes);

    /// <inheritdoc cref="EvaluateLargestVisibleEntryBytes(Session, int)"/>
    private static (bool exceeds, long largestBytes) EvaluateLargestVisibleEntryBytes(IEnumerable<SessionEntry> entries, int thresholdBytes)
    {
        if (thresholdBytes <= 0)
        {
            return (false, 0);
        }

        long largest = 0;
        foreach (var entry in entries)
        {
            if (!SessionContextProjector.IsVisibleInLiveContext(entry))
            {
                continue;
            }

            // #3536: size the entry by everything that reaches the provider, not by Content alone.
            // The previous form read entry.Content, skipped the row outright when it was empty, and
            // therefore costed a tool-start row carrying 27,354 characters of arguments at ZERO -
            // the single largest visible entries on the motivating session were invisible to the
            // bloat trigger they were supposed to fire.
            var bytes = Encoding.UTF8.GetByteCount(entry.Content ?? string.Empty)
                + Encoding.UTF8.GetByteCount(entry.ToolArgs ?? string.Empty)
                + Encoding.UTF8.GetByteCount(entry.ThinkingContent ?? string.Empty);
            if (bytes > largest)
            {
                largest = bytes;
            }
        }

        return (largest >= thresholdBytes, largest);
    }

    /// <summary>
    /// #3681: measures a single entry exactly as the #1599/#3536 bloat trigger does - Content plus
    /// ToolArgs plus ThinkingContent, in UTF-8 bytes - so the signature and the trigger can never
    /// disagree about which entries are oversized.
    /// </summary>
    private static long MeasureEntryBytes(SessionEntry entry)
        => Encoding.UTF8.GetByteCount(entry.Content ?? string.Empty)
            + Encoding.UTF8.GetByteCount(entry.ToolArgs ?? string.Empty)
            + Encoding.UTF8.GetByteCount(entry.ThinkingContent ?? string.Empty);

    /// <summary>
    /// #3681: builds a stable fingerprint of the LLM-VISIBLE entries that are at or above
    /// <paramref name="thresholdBytes"/>, or <c>null</c> when there are none (or the byte signal is
    /// disabled).
    ///
    /// The fingerprint is what makes the suppression recorded by
    /// <see cref="IneffectiveByteCompactionMetadataKey"/> scoped to the UNCHANGED oversized entry
    /// rather than a blanket latch. It folds in the threshold itself, so raising or lowering the
    /// threshold re-arms the trigger, and a content hash per oversized entry, so an entry that is
    /// removed, edited, or marked <c>IsHistory</c> (and therefore no longer visible) changes the
    /// fingerprint and the byte trigger fires again.
    /// </summary>
    internal static string? BuildOversizedSignature(IEnumerable<SessionEntry> entries, int thresholdBytes)
    {
        if (thresholdBytes <= 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var entry in entries)
        {
            if (!SessionContextProjector.IsVisibleInLiveContext(entry))
            {
                continue;
            }

            var bytes = MeasureEntryBytes(entry);
            if (bytes < thresholdBytes)
            {
                continue;
            }

            var material = string.Concat(
                entry.Role.Value, "\u0001",
                entry.Content ?? string.Empty, "\u0001",
                entry.ToolArgs ?? string.Empty, "\u0001",
                entry.ThinkingContent ?? string.Empty);
            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(material)));
            parts.Add($"{bytes}:{hash}");
        }

        return parts.Count == 0 ? null : $"t{thresholdBytes}|{string.Join(",", parts)}";
    }

    /// <summary>
    /// #3681: reads the recorded ineffective-byte-compaction fingerprint, or <c>null</c> when none is
    /// recorded. Absence means "never suppressed", exactly like the provider-token read - it is never
    /// fabricated into a match.
    /// </summary>
    private static string? ReadIneffectiveByteCompactionSignature(Session session)
    {
        if (session.Metadata is null ||
            !session.Metadata.TryGetValue(IneffectiveByteCompactionMetadataKey, out var raw))
        {
            return null;
        }

        return raw as string is { Length: > 0 } value ? value : null;
    }

    /// <summary>
    /// Extracts the raw LLM summary text from the most recent compaction summary entry in the
    /// entries-to-summarise list. The guardrail prefix is stripped so it is not re-processed
    /// as instructions in the next cycle's prompt.
    /// Returns null when no prior summary exists (first compaction cycle).
    /// </summary>
    private static string? ExtractPriorSummary(IReadOnlyList<SessionEntry> entriesToSummarize)
    {
        var summaryEntry = entriesToSummarize
            .LastOrDefault(e => e.IsCompactionSummary);
        if (summaryEntry is null) return null;

        var content = summaryEntry.Content ?? string.Empty;
        // Strip the guardrail prefix that was prepended when the entry was stored.
        if (content.StartsWith(SummaryPrefix, StringComparison.Ordinal))
            content = content[SummaryPrefix.Length..].TrimStart('\n');
        return string.IsNullOrWhiteSpace(content) ? null : content;
    }

    /// <summary>
    /// Builds an effective <see cref="CompactionOptions"/> by substituting the
    /// <c>auxiliary.compression</c> model when the caller did not specify an explicit
    /// <see cref="CompactionOptions.SummarizationModel"/>.
    /// If no aux model is configured the options are returned unchanged (the existing
    /// default waterfall in <see cref="ResolveModel"/> continues to apply).
    /// Emits a startup-visible warning when no aux model is configured and no explicit
    /// model was requested so operators know the primary model will be used.
    /// </summary>
    private CompactionOptions ResolveEffectiveOptions(CompactionOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SummarizationModel))
            return options; // explicit override wins

        var compressionModel = _platformConfig?.CurrentValue?.Gateway?.Auxiliary?.Compression;
        if (!string.IsNullOrWhiteSpace(compressionModel))
        {
            _logger.LogDebug(
                "Compaction: using auxiliary.compression model {CompressionModel} for summarisation.",
                compressionModel);
            return options with { SummarizationModel = compressionModel };
        }

        _logger.LogDebug(
            "Compaction: no auxiliary.compression configured -- falling back to primary model waterfall.");
        return options;
    }
}
