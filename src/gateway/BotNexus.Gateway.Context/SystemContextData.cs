namespace BotNexus.Gateway.Context;

internal sealed record SystemContextData(
    SystemContextParams Parameters,
    IReadOnlyList<string> RawToolNames,
    IReadOnlySet<string> NormalizedTools,
    bool HasGateway,
    bool HasCronTool,
    bool HasUpdatePlanTool,
    string ReadToolName,
    string ExecToolName,
    string ProcessToolName,
    string? RuntimeChannel,
    IReadOnlyList<string> RuntimeCapabilities,
    bool InlineButtonsEnabled,
    IReadOnlyList<ContextFile> StableContextFiles,
    IReadOnlyList<ContextFile> DynamicContextFiles)
{
    public bool IsMinimal => Parameters.SystemContextMode is SystemContextMode.Minimal;
}
