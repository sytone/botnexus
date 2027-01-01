using System.Globalization;
using BotNexus.Agent.Providers.Core;

namespace BotNexus.Accounting;

public enum ProviderAttemptOutcome { Succeeded = 1, Failed = 2, Cancelled = 3, Incomplete = 4 }
public enum ProviderUsagePurpose { Foreground = 0, Delegated = 1, Compaction = 2, Auxiliary = 3, Summary = 4 }

/// <summary>
/// One invocation, not a cumulative turn or stream sample. Only host correlation, catalogue
/// identifiers and measurements cross this boundary. Invalid identifiers are omitted rather
/// than truncated (a truncated owner could charge a different session).
/// </summary>
public sealed record ProviderAttemptUsage
{
    public Guid AttemptId { get; }
    public DateTimeOffset RecordedAt { get; }
    public string? SessionId { get; }
    public string? ParentSessionId { get; }
    public string? RunId { get; }
    public string? Provider { get; }
    public string? ModelId { get; }
    public ProviderUsagePurpose Purpose { get; }
    public ProviderAttemptOutcome Outcome { get; }
    public ReportedUsage? Reported { get; }

    public ProviderAttemptUsage(Guid attemptId, DateTimeOffset recordedAt, string? SessionId,
        string? parentSessionId, string? runId, string? provider, string? modelId,
        ProviderUsagePurpose purpose, ProviderAttemptOutcome outcome, ReportedUsage? reported)
    {
        if (attemptId == Guid.Empty) throw new ArgumentException("Missing attempt identifier.", nameof(attemptId));
        AttemptId = attemptId;
        RecordedAt = recordedAt.ToUniversalTime();
        this.SessionId = SafeSession(SessionId);
        ParentSessionId = SafeSession(parentSessionId);
        RunId = SafeRun(runId);
        Provider = SafeLabel(provider);
        ModelId = SafeLabel(modelId);
        Purpose = Enum.IsDefined(purpose) ? purpose : ProviderUsagePurpose.Auxiliary;
        Outcome = Enum.IsDefined(outcome) ? outcome : ProviderAttemptOutcome.Incomplete;
        Reported = reported;
    }

    /// <summary>Mint a fresh attempt once at terminal observation; retry persistence with the same instance.</summary>
    public static ProviderAttemptUsage Create(GenerationOptions? options, string provider, string modelId,
        ProviderAttemptOutcome outcome, ReportedUsage? reported) =>
        new(Guid.NewGuid(), DateTimeOffset.UtcNow, options?.SessionId, options?.UsageParentSessionId,
            options?.UsageRunId, provider, modelId, options?.UsagePurpose ?? ProviderUsagePurpose.Foreground,
            outcome, reported);

    private static string? SafeRun(string? value)
    {
        if (value is not { Length: > 0 and <= 36 }) return null;
        if (value.Length == 32 && Guid.TryParseExact(value, "N", out _)
            || value.Length == 36 && Guid.TryParseExact(value, "D", out _)) return value;
        return value.StartsWith("run-", StringComparison.Ordinal) && value.Length is > 4 and <= 24
            && value.AsSpan(4).IndexOfAnyExceptInRange('0', '9') < 0 ? value : null;
    }

    private static string? SafeSession(string? value)
    {
        if (value is not { Length: > 0 and <= 256 }) return null;
        // Peel child pairs from the right: a sanitized heartbeat or memory label can
        // be empty, so the root itself can contain a double colon.
        var root = value;
        while (true)
        {
            if (SafeLabel(root) is not null || IsTriggerRoot(root)) return value;
            var labelSeparator = root.LastIndexOf("::", StringComparison.Ordinal);
            if (labelSeparator < 0 || SafeLabel(root[(labelSeparator + 2)..]) is null) return null;
            var parent = root[..labelSeparator];
            var kindSeparator = parent.LastIndexOf("::", StringComparison.Ordinal);
            if (kindSeparator < 0 || parent[(kindSeparator + 2)..] is not ("subagent" or "soul")) return null;
            root = parent[..kindSeparator];
        }
    }

    private static bool IsTriggerRoot(string root)
    {
        if (root.Split(':') is not [var trigger, var label, var timestamp, var suffix]) return false;
        // Cron uses a full N-format GUID; heartbeat and memory flush use its first eight digits.
        var suffixLength = trigger switch
        {
            "cron" => 32,
            "heartbeat" or "memory" => 8,
            _ => 0
        };
        return suffixLength != 0 && suffix.Length == suffixLength && suffix.All(char.IsAsciiHexDigit)
            && (trigger != "cron" || label.Length > 0)
            && label.Length <= 40 && !label.StartsWith('-') && !label.EndsWith('-')
            && label.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') && !HasCredentialPrefix(label)
            && timestamp.Length == 14 && timestamp.All(char.IsAsciiDigit)
            && DateTime.TryParseExact(timestamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static string? SafeLabel(string? value)
    {
        if (value is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(value[0])
            || value.Contains("..", StringComparison.Ordinal)
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            return null;
        return HasCredentialPrefix(value) ? null : value;
    }

    private static bool HasCredentialPrefix(string value) =>
        value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("gh", StringComparison.OrdinalIgnoreCase) && value.Length > 3 && value[3] == '_'
            || value.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("eyJ", StringComparison.Ordinal);
    }
}
