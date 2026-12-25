using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>
/// Response shape of <c>GET {endpoints.api}/models</c>. The endpoint enumerates
/// every model the authenticated user is entitled to invoke through GitHub Copilot.
/// </summary>
public sealed class CopilotModelsResponse
{
    [JsonPropertyName("data")]
    public List<CopilotModelInfo>? Data { get; set; }

    [JsonPropertyName("object")]
    public string? Object { get; set; }
}

/// <summary>
/// Metadata for a single Copilot-hosted model. Captures the fields used by the
/// <c>copilot models</c> CLI command for display; full provider-specific tuning
/// metadata is intentionally not modelled.
/// </summary>
public sealed class CopilotModelInfo
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("vendor")]
    public string? Vendor { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("model_picker_enabled")]
    public bool ModelPickerEnabled { get; set; }

    [JsonPropertyName("preview")]
    public bool Preview { get; set; }

    [JsonPropertyName("capabilities")]
    public CopilotModelCapabilities? Capabilities { get; set; }

    [JsonPropertyName("billing")]
    public CopilotModelBilling? Billing { get; set; }

    /// <summary>
    /// The wire endpoints Copilot advertises for this model (e.g. <c>/v1/messages</c>,
    /// <c>/responses</c>, <c>/chat/completions</c>). #1762: when present this is the
    /// authoritative signal for endpoint routing and is preferred over the model-name
    /// heuristic. Absent on older / edge responses, in which case the name heuristic applies.
    /// </summary>
    [JsonPropertyName("supported_endpoints")]
    public List<string>? SupportedEndpoints { get; set; }
}

public sealed class CopilotModelCapabilities
{
    [JsonPropertyName("family")]
    public string? Family { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("tokenizer")]
    public string? Tokenizer { get; set; }

    [JsonPropertyName("supports")]
    public CopilotModelSupports? Supports { get; set; }

    [JsonPropertyName("limits")]
    public Dictionary<string, JsonElement>? Limits { get; set; }
}

public sealed class CopilotModelSupports
{
    [JsonPropertyName("streaming")]
    public bool? Streaming { get; set; }

    [JsonPropertyName("tool_calls")]
    public bool? ToolCalls { get; set; }

    [JsonPropertyName("parallel_tool_calls")]
    public bool? ParallelToolCalls { get; set; }

    [JsonPropertyName("vision")]
    public bool? Vision { get; set; }

    [JsonPropertyName("structured_outputs")]
    public bool? StructuredOutputs { get; set; }

    /// <summary>Null means legacy silence; explicit false defeats adaptive family inference.</summary>
    [JsonPropertyName("adaptive_thinking")]
    public bool? AdaptiveThinking { get; set; }

    /// <summary>Null means legacy silence; empty/false disables advertised effort.</summary>
    [JsonPropertyName("reasoning_effort")]
    [JsonConverter(typeof(CopilotReasoningEffortConverter))]
    public IReadOnlyList<string>? ReasoningEffort { get; set; }

    /// <summary>
    /// Whether Copilot advertises the extended (long) context window for this model. Nullable on
    /// purpose (#3364): <see langword="null"/> means the payload is SILENT and the family heuristic
    /// decides, whereas an explicit <see langword="false"/> is a provider statement that the model
    /// has one window only and must never be widened to a 1M tier it would reject.
    /// </summary>
    [JsonPropertyName("long_context")]
    public bool? LongContext { get; set; }
}

public sealed class CopilotModelBilling
{
    /// <summary>
    /// Gets whether Copilot explicitly classifies this as a premium model, or
    /// <see langword="null"/> when discovery did not supply the field.
    /// </summary>
    [JsonPropertyName("is_premium")]
    public bool? IsPremium { get; set; }

    /// <summary>
    /// Gets the provider-supplied premium-request multiplier, or
    /// <see langword="null"/> when discovery did not supply one.
    /// </summary>
    [JsonPropertyName("multiplier")]
    public double? Multiplier { get; set; }

    [JsonPropertyName("restricted_to")]
    public List<string>? RestrictedTo { get; set; }
}
