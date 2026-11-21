using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot.Headers;

/// <summary>Truthful shared Copilot client identity, API versions and per-request correlation defaults.</summary>
public static class CopilotClientPolicy
{
    /// <summary>Qualified metadata API version; it is not the inference version.</summary>
    public const string MetadataVersion = "2026-09-21";
    /// <summary>Qualified ordinary inference and routing API version.</summary>
    public const string InferenceVersion = "2026-08-01";
    /// <summary>BotNexus identity; never impersonates the upstream CLI or editor.</summary>
    public const string ClientVersion = "BotNexus/1.0";

    /// <summary>Creates ordinary transport defaults, preserving explicit request correlation and intent.</summary>
    public static CopilotHeaderOptions InferenceOptions(CopilotHeaderOptions? supplied) => new(
        IntegrationId: "vscode-chat",
        ApiVersion: InferenceVersion,
        EditorVersion: ClientVersion,
        InteractionId: CopilotInteractionId.Resolve(supplied),
        IntentOverride: supplied?.IntentOverride);

    /// <summary>Returns a fresh non-secret request header map for discovery or inference.</summary>
    public static IReadOnlyDictionary<string, string> CreateHeaders(string apiVersion, CopilotHeaderOptions? supplied = null)
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = ClientVersion,
            ["Editor-Version"] = ClientVersion,
            ["Editor-Plugin-Version"] = ClientVersion,
            ["Copilot-Integration-Id"] = "vscode-chat",
            ["X-GitHub-Api-Version"] = apiVersion,
            ["X-Interaction-Id"] = CopilotInteractionId.Resolve(supplied)
        };

    /// <summary>Replaces client-identity headers without touching authorization or account attribution.</summary>
    public static void Apply(HttpRequestMessage request, string apiVersion, CopilotHeaderOptions? supplied = null)
    {
        foreach (var (key, value) in CreateHeaders(apiVersion, supplied))
        {
            request.Headers.Remove(key);
            request.Headers.TryAddWithoutValidation(key, value);
        }
    }
}
