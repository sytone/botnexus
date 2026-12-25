using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the MemoryGuidance section's content and source dependencies.</summary>
public sealed class MemoryGuidanceSection() : ContextSection(
    "memory-guidance", "Memory protocol", 60, ContextPlacement.Capability, "memory",
    visibility: ContextVisibility.OwnerPrivate)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.MemoryContextInjection];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.IsMinimal, data.Parameters.MemoryContextInjection, data.NormalizedTools, data.Parameters.Scope);
    }

    private const string MemoryContextInjectionFull = "full";
    private const string MemoryContextInjectionSummary = "summary";
    private const string MemoryContextInjectionNone = "none";

    /// <summary>Renders the MemoryGuidance block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal, IReadOnlySet<string> availableTools)
    {
        return Render(isMinimal, null, availableTools);
    }

    /// <summary>Renders the MemoryGuidance block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(bool isMinimal, string? promptInjectionMode, IReadOnlySet<string> availableTools)
    {
        return Render(isMinimal, promptInjectionMode, availableTools, ConversationScope.Private);
    }

    /// <summary>Renders the MemoryGuidance block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(
        bool isMinimal,
        string? promptInjectionMode,
        IReadOnlySet<string> availableTools,
        ConversationScope scope)
    {
        if (isMinimal)
            return [];

        if (scope == ConversationScope.Shared)
            return [];

        var mode = NormalizeMemoryContextInjection(promptInjectionMode);
        if (string.Equals(mode, MemoryContextInjectionNone, StringComparison.Ordinal))
            return [];

        if (string.Equals(mode, MemoryContextInjectionSummary, StringComparison.Ordinal))
        {
            return
            [
                "Memory context is a selected snapshot refreshed at safe interaction and completed-tool boundaries.",
                BuildMemoryWriteGuidance(availableTools),
                "Persisted changes become eligible for the next context refresh; retrieval tools can provide additional detail.",
                ""
            ];
        }

        return
        [
            "Memory context is a selected snapshot refreshed at safe interaction and completed-tool boundaries.",
            BuildMemoryWriteGuidance(availableTools),
            "Use `MEMORY.md` as long-lived consolidated context and `memory/YYYY-MM-DD.md` as append-only daily notes.",
            "Do not rewrite prior memory notes in-place during normal turns; append durable updates instead.",
            "Persisted changes become eligible for the next context refresh; retrieval tools can provide additional detail.",
            ""
        ];
    }

    private static string NormalizeMemoryContextInjection(string? promptInjectionMode)
    {
        if (string.IsNullOrWhiteSpace(promptInjectionMode))
            return MemoryContextInjectionFull;

        var normalized = promptInjectionMode.Trim().ToLowerInvariant();
        return normalized is MemoryContextInjectionSummary or MemoryContextInjectionNone
            ? normalized
            : MemoryContextInjectionFull;
    }

    private static string BuildMemoryWriteGuidance(IReadOnlySet<string> availableTools) =>
        availableTools.Contains("memory_save")
            ? "Use `memory_save` for durable memory writes."
            : "Use the runtime's memory-write capability for durable memory writes when available.";
}
