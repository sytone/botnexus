namespace BotNexus.Gateway.Context;

/// <summary>
/// Specifies supported values for prompt section.
/// </summary>
public enum ContextSectionKind
{
    Tools = 100,
    Safety = 200,
    ExecutionBias = 220,
    ContextFiles = 400,
    Runtime = 600
}
