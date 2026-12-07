namespace BotNexus.Gateway.Prompts;

/// <summary>
/// Represents context file.
/// </summary>
public sealed record ContextFile(string Path, string Content)
{
    /// <summary>
    /// Known producer placement, so memory provenance need not be guessed from a filename.
    /// Gateway file assembly supports World, Agent, Memory and Conversation; other zones require dedicated sections.
    /// </summary>
    public PromptPlacement? Placement { get; init; }
}
