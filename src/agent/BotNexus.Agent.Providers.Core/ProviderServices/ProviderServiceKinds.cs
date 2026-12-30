namespace BotNexus.Agent.Providers.Core.ProviderServices;

/// <summary>
/// Well-known service kinds a provider may bind for an agent's provider instance. A kind names a
/// capability, never a provider: any provider able to serve it may contribute a binding.
/// </summary>
public static class ProviderServiceKinds
{
    /// <summary>
    /// An MCP server exposing web search, authenticated with the provider instance's credential.
    /// </summary>
    public const string WebSearchMcp = "web-search-mcp";
}
