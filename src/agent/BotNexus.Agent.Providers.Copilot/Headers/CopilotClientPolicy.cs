using System.Runtime.InteropServices;
using BotNexus.Agent.Providers.Core.Utilities;

namespace BotNexus.Agent.Providers.Copilot.Headers;

/// <summary>
/// Shared Copilot client identity, API versions and per-request correlation defaults.
/// BotNexus presents the GitHub Copilot desktop app identity captured from app 1.8.0
/// traffic so Copilot routes, entitles and serves BotNexus requests (including Fusion
/// Standard) exactly as it does for the app. Every Copilot discovery, routing and
/// inference request takes its identity from this one policy, so updating the captured
/// app version is a single-file change.
/// </summary>
public static class CopilotClientPolicy
{
    /// <summary>Qualified metadata API version; it is not the inference version.</summary>
    public const string MetadataVersion = "2026-09-21";
    /// <summary>Qualified ordinary inference and routing API version.</summary>
    public const string InferenceVersion = "2026-08-01";
    /// <summary>Copilot app integration identity sent as <c>Copilot-Integration-Id</c>.</summary>
    public const string IntegrationId = "copilot-developer-app";
    /// <summary>Copilot app editor identity sent as <c>Editor-Version</c>.</summary>
    public const string EditorVersion = "github/autopilot/1.8.0";
    /// <summary>Copilot SDK harness the app embeds, sent as <c>Copilot-Harness-Id</c>.</summary>
    public const string HarnessId = "copilot-sdk";
    /// <summary>Copilot SDK harness version the app embeds, sent as <c>Copilot-Harness-Version</c>.</summary>
    public const string HarnessVersion = "1.0.126-4";
    /// <summary>Default <c>Openai-Intent</c> the app sends for agent conversation traffic.</summary>
    public const string ConversationIntent = "conversation-agent";

    private static readonly string PlatformToken =
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win32"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "darwin"
        : "linux";

    /// <summary>User agent the app sends on metadata probes (no client suffix).</summary>
    public static string MetadataUserAgent { get; } = $"copilot/{HarnessVersion} ({PlatformToken} unknown) term/unknown";

    /// <summary>User agent the app sends on routing and inference calls.</summary>
    public static string InferenceUserAgent { get; } = MetadataUserAgent + " client/github/autopilot";

    /// <summary>Creates ordinary transport defaults, preserving explicit request correlation and intent.</summary>
    public static CopilotHeaderOptions InferenceOptions(CopilotHeaderOptions? supplied) => new(
        IntegrationId: IntegrationId,
        ApiVersion: InferenceVersion,
        EditorVersion: EditorVersion,
        InteractionId: CopilotInteractionId.Resolve(supplied),
        IntentOverride: string.IsNullOrEmpty(supplied?.IntentOverride) ? ConversationIntent : supplied.IntentOverride);

    /// <summary>Returns a fresh non-secret request header map for discovery, routing or inference.</summary>
    public static IReadOnlyDictionary<string, string> CreateHeaders(string apiVersion, CopilotHeaderOptions? supplied = null)
        => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = apiVersion == MetadataVersion ? MetadataUserAgent : InferenceUserAgent,
            ["Editor-Version"] = EditorVersion,
            ["Copilot-Integration-Id"] = IntegrationId,
            ["Copilot-Harness-Id"] = HarnessId,
            ["Copilot-Harness-Version"] = HarnessVersion,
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
