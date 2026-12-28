using System.Text.Json.Serialization;
using BotNexus.Agent.Providers.Copilot;

namespace BotNexus.Gateway.Configuration;

/// <summary>Internal-use local credential scope. Token is excluded from serialization and diagnostics.</summary>
public sealed class CopilotAccountCredential(string instance, string generation, string oauthToken, CopilotAuthority? authority = null)
{
    /// <summary>Canonical configured instance.</summary>
    public string Instance { get; } = instance;
    /// <summary>Process-keyed, non-secret generation fingerprint.</summary>
    public string Generation { get; } = generation;
    /// <summary>OAuth credential for internal discovery only; never serialize.</summary>
    [JsonIgnore]
    public string OAuthToken { get; } = oauthToken;
    /// <summary>
    /// The authority that issued <see cref="OAuthToken"/>; account discovery and quota must be read
    /// from this authority only, so a GHE.com token never reaches api.github.com.
    /// </summary>
    public CopilotAuthority Authority { get; } = authority ?? CopilotAuthority.GitHub;
    /// <summary>Safe diagnostic description containing no credential.</summary>
    public override string ToString() => "Copilot account credential";
}
