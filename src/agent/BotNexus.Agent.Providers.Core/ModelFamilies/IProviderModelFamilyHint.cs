namespace BotNexus.Agent.Providers.Core.ModelFamilies;

/// <summary>
/// Names the single model family a provider instance exclusively serves, so hosts can still pick
/// family-specific guidance and context-file variants (for example <c>AGENTS.claude.md</c>) for a
/// model served under a vanity id that carries no family name (#3104). The model id always wins
/// when it identifies a family; this hint is only the fallback.
/// </summary>
/// <remarks>
/// A provider package registers a hint only for instances whose entire catalogue belongs to one
/// family. A broker that serves models from several vendors proves nothing about the family and
/// must return <c>null</c>. Family names are the lowercase variant-suffix vocabulary shared with
/// context files, such as <c>claude</c>, <c>gpt</c>, <c>gemini</c>, <c>copilot</c> or <c>deepseek</c>.
/// Hosts resolve the hint once per prompt build, so implementations must be pure and allocation-free.
/// </remarks>
public interface IProviderModelFamilyHint : IProviderContract
{
    /// <summary>
    /// Returns the family every model served by <paramref name="providerId"/> belongs to, or
    /// <c>null</c> when this package does not own that provider id or the instance serves several
    /// families. Provider ids compare case-insensitively.
    /// </summary>
    /// <param name="providerId">The trimmed, non-blank provider instance id.</param>
    string? FamilyFor(string providerId);
}