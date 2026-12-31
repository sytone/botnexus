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
        var parts = value.Split("::", StringSplitOptions.None);
        if (parts.Length % 2 == 0) return null;
        if (parts[0].StartsWith("cron:", StringComparison.Ordinal))
        {
            var job = parts[0].Split(':');
            if (job.Length != 4 || SafeLabel(job[1]) is null || job[2].Length != 14
                || !job[2].All(char.IsAsciiDigit) || job[3].Length != 32 || !Guid.TryParseExact(job[3], "N", out _))
                return null;
        }
        else if (SafeLabel(parts[0]) is null) return null;
        for (var i = 1; i < parts.Length; i += 2)
        {
            if (parts[i] is not ("subagent" or "soul") || SafeLabel(parts[i + 1]) is null) return null;
        }
        return value;
    }

    private static string? SafeLabel(string? value)
    {
        if (value is not { Length: > 0 and <= 128 } || !char.IsAsciiLetterOrDigit(value[0])
            || value.Contains("..", StringComparison.Ordinal)
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            return null;
        if (value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("gh", StringComparison.OrdinalIgnoreCase) && value.Length > 3 && value[3] == '_'
            || value.StartsWith("github_pat_", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("eyJ", StringComparison.Ordinal))
            return null;
        return value;
    }
}
