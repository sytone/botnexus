namespace BotNexus.Agent.Providers.Copilot;

/// <summary>
/// The logical name of the HTTP client every Copilot request uses: the inference transports, Fusion
/// routing and model discovery. Hosts register it with a redirect-refusing primary handler
/// (<see cref="CopilotOAuth.CreateNoRedirectHandler"/>) so a redirect from a trusted tenant endpoint
/// cannot carry a token-bearing request to another authority (#4789).
/// </summary>
public static class CopilotHttpClient
{
    /// <summary>The named-client key.</summary>
    public const string Name = "BotNexus.Copilot";
}
