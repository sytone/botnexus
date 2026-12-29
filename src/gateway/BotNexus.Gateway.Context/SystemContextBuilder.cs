using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Assembles discovered context producers from resolved interaction inputs.</summary>
public static class SystemContextBuilder
{
    private const string SystemContextDataKey = "gateway";

    /// <summary>Serializes the versioned manifest; provider history, schemas and permissions stay separate.</summary>
    public static string Build(SystemContextParams @params) => Compose(@params).Text;

    /// <summary>Exposes source metadata, sizes and revisions without injecting diagnostics into the prompt.</summary>
    public static ContextComposition Compose(SystemContextParams @params)
    {
        ArgumentNullException.ThrowIfNull(@params);

        var toolRegistry = new ToolNameRegistry(@params.SystemContextMode == SystemContextMode.None ? [] : @params.ToolNames);
        var rawToolNames = toolRegistry.RawTools;
        var normalizedTools = toolRegistry.NormalizedTools;
        var isMinimal = @params.SystemContextMode is SystemContextMode.Minimal;
        var hasGateway = normalizedTools.Contains("gateway");
        var hasCronTool = normalizedTools.Contains("cron") || @params.ToolNames is null;
        var hasUpdatePlanTool = normalizedTools.Contains("update_plan");
        var readToolName = toolRegistry.Resolve("read");
        var execToolName = toolRegistry.Resolve("exec");
        var processToolName = toolRegistry.Resolve("process");
        var runtimeChannel = @params.Runtime?.Channel?.Trim().ToLowerInvariant();
        var runtimeCapabilities = ContextText.NormalizeCapabilityIds(@params.Runtime?.Capabilities ?? []);
        var inlineButtonsEnabled = runtimeCapabilities.Contains("inlinebuttons", StringComparer.Ordinal);

        var contextFiles = (@params.SystemContextMode == SystemContextMode.None ? [] : @params.ContextFiles ?? [])
            .Where(static file => !string.IsNullOrWhiteSpace(file.Path)).ToList();
        var orderedContextFiles = ContextFileOrdering.SortForContext(contextFiles);
        var stableContextFiles = orderedContextFiles.Where(static file => ContextFileOrdering.GetPlacement(file) <= ContextPlacement.Capability).ToList();
        var dynamicContextFiles = orderedContextFiles.Where(static file => ContextFileOrdering.GetPlacement(file) > ContextPlacement.Capability).ToList();

        var promptContext = new ContextResolutionContext
        {
            WorkspaceDir = @params.WorkspaceDir,
            ContextFiles = contextFiles,
            IsIdentityOnly = @params.SystemContextMode == SystemContextMode.None,
            AvailableTools = normalizedTools,
            CacheIdentity = $"{@params.Runtime?.AgentId}\n{@params.Runtime?.SessionId}\n{@params.Scope}",
            IsShared = @params.Scope == ConversationScope.Shared,
            IsMinimal = isMinimal,
            Channel = runtimeChannel,
            Extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [SystemContextDataKey] = new SystemContextData(
                    @params,
                    rawToolNames,
                    normalizedTools,
                    hasGateway,
                    hasCronTool,
                    hasUpdatePlanTool,
                    readToolName,
                    execToolName,
                    processToolName,
                    runtimeChannel,
                    runtimeCapabilities,
                    inlineButtonsEnabled,
                    stableContextFiles,
                    dynamicContextFiles),
                [ModelGuidanceSection.ModelIdExtensionKey] = @params.Runtime?.Model,
                [ModelGuidanceSection.ProviderFamilyExtensionKey] = @params.Runtime?.ProviderModelFamily
            }
        };

        var pipeline = new ContextPipeline(@params.SnapshotCache, ContextPlacement.Conversation);
        foreach (var section in ContextSectionRegistry.Shared.Sections)
            pipeline.Add(section);

        if (@params.SystemContextMode != SystemContextMode.None)
            pipeline.AddContributors(@params.ContextContributors ?? []);
        foreach (var contribution in @params.SystemContextMode == SystemContextMode.None ? [] : @params.HookContributions)
        {
            var definition = contribution.Definition
                ?? throw new InvalidOperationException("Host hook contributions must declare section metadata.");
            pipeline.Add(new LambdaContextSection(definition.Order, _ => contribution.Lines, definition: definition));
        }

        return pipeline.Compose(promptContext) with { IncludeCacheBoundary = @params.SystemContextMode != SystemContextMode.None };
    }
}
