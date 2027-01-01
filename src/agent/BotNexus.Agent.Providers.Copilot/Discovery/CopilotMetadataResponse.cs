using System.Text;
using System.Text.Json;

namespace BotNexus.Agent.Providers.Copilot.Discovery;

/// <summary>
/// One current metadata observation. Tier eligibility is discovery evidence only: it decides
/// which Fusion selections are offered, never authorizes a run or supplies an execution lease.
/// </summary>
/// <param name="Models">The concrete model catalog.</param>
/// <param name="FusionModelIds">
/// The synthetic Fusion model ids whose tier is enabled and pickable for this account, in
/// Standard, High, Max order.
/// </param>
public sealed record CopilotMetadataResponse(CopilotModelsResponse Models, IReadOnlyList<string> FusionModelIds);

/// <summary>Parses the bounded, qualified models.data and auto.tiers metadata envelope.</summary>
public static class CopilotMetadataParser
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const string ErrorMessage = "Copilot metadata response is incompatible.";

    /// <summary>
    /// Parses metadata with depth 32, at most 4096 descriptors and 64 tiers.
    /// Missing or malformed critical fields and duplicate JSON properties/identities deny.
    /// Known non-chat cards count toward the bounds but do not require chat limits or enter the catalogue.
    /// Bounded unknown fields are ignored, never searched for nested descriptors.
    /// </summary>
    public static CopilotMetadataResponse Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            Require(json.Length <= MaxBytes && Encoding.UTF8.GetByteCount(json) <= MaxBytes);
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            ValidateDuplicateProperties(root);
            var models = Object(root, "models");
            _ = Text(models, "object");
            var data = Array(models, "data", 4096);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<CopilotModelInfo>(data.GetArrayLength());
            foreach (var entry in data.EnumerateArray())
            {
                Require(entry.ValueKind == JsonValueKind.Object);
                Require(ids.Add(Text(entry, "id")));
                var capabilities = Object(entry, "capabilities");
                if (capabilities.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString() is "decisions" or "image" or "embeddings" or "completion")
                    continue;

                ValidateModel(entry, capabilities);
                entries.Add(entry.Deserialize<CopilotModelInfo>() ?? throw new InvalidOperationException(ErrorMessage));
            }
            var auto = Object(root, "auto");
            _ = Text(auto, "default_tier");
            var tiers = Array(auto, "tiers", 64);
            var tierIds = new HashSet<string>(StringComparer.Ordinal);
            var eligible = new HashSet<string>(StringComparer.Ordinal);
            foreach (var tier in tiers.EnumerateArray())
            {
                var id = Text(tier, "id");
                Require(tierIds.Add(id));
                var type = Text(tier, "type");
                var level = Text(tier, "tier_level");
                var status = Object(tier, "status");
                var enabled = OptionalBoolean(status, "enabled");
                var picker = OptionalBoolean(status, "tier_picker_enabled");
                if (enabled == true && picker == true && FusionModelId(id, type, level) is { } modelId)
                    eligible.Add(modelId);
            }
            string[] order = [Fusion.CopilotFusionProvider.StandardModelId, Fusion.CopilotFusionProvider.HighModelId, Fusion.CopilotFusionProvider.MaxModelId];
            return new CopilotMetadataResponse(
                new CopilotModelsResponse { Object = "list", Data = entries },
                [.. order.Where(eligible.Contains)]);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or OverflowException)
        {
            // Neither provider JSON, property paths nor a parser inner exception escape this boundary.
            throw new InvalidOperationException(ErrorMessage);
        }
    }

    private static string? FusionModelId(string id, string type, string level) => (id, type, level) switch
    {
        ("balance", "auto", "standard") => Fusion.CopilotFusionProvider.StandardModelId,
        (Fusion.CopilotFusionProvider.HighTier, "fusion", "high") => Fusion.CopilotFusionProvider.HighModelId,
        (Fusion.CopilotFusionProvider.MaxTier, "fusion", "max") => Fusion.CopilotFusionProvider.MaxModelId,
        _ => null
    };

    private static void ValidateModel(JsonElement entry, JsonElement capabilities)
    {
        var limits = Object(capabilities, "limits");
        var context = PositiveInteger(limits, "max_context_window_tokens");
        var prompt = PositiveInteger(limits, "max_prompt_tokens");
        _ = PositiveInteger(limits, "max_output_tokens");
        Require(prompt <= context);
        if (entry.TryGetProperty("supported_endpoints", out var endpoints) && endpoints.ValueKind != JsonValueKind.Null)
            ValidateStrings(endpoints, 64);
        if (capabilities.TryGetProperty("supports", out var supports) && supports.ValueKind != JsonValueKind.Null)
        {
            Require(supports.ValueKind == JsonValueKind.Object);
            foreach (var field in new[] { "adaptive_thinking", "streaming", "tool_calls", "vision", "parallel_tool_calls", "structured_outputs", "long_context" })
                _ = OptionalBoolean(supports, field);
            if (supports.TryGetProperty("reasoning_effort", out var effort) && effort.ValueKind != JsonValueKind.Null)
            {
                if (effort.ValueKind != JsonValueKind.False)
                    ValidateStrings(effort, 16);
            }
        }
    }

    private static void ValidateStrings(JsonElement array, int maximum)
    {
        Require(array.ValueKind == JsonValueKind.Array && array.GetArrayLength() <= maximum);
        foreach (var value in array.EnumerateArray())
            Require(value.ValueKind == JsonValueKind.String && IsValidText(value.GetString()));
    }

    private static int PositiveInteger(JsonElement parent, string name)
    {
        Require(parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number);
        Require(value.TryGetInt32(out var number) && number > 0);
        return number;
    }

    private static JsonElement Object(JsonElement parent, string name)
    {
        Require(parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out _));
        var value = parent.GetProperty(name);
        Require(value.ValueKind == JsonValueKind.Object);
        return value;
    }

    private static JsonElement Array(JsonElement parent, string name, int maximum)
    {
        Require(parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= maximum);
        return value;
    }

    private static string Text(JsonElement parent, string name)
    {
        Require(parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out _));
        var value = parent.GetProperty(name);
        Require(value.ValueKind == JsonValueKind.String);
        var text = value.GetString();
        Require(IsValidText(text));
        return text ?? throw new InvalidOperationException(ErrorMessage);
    }

    private static bool IsValidText(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl);

    private static bool? OptionalBoolean(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        Require(value.ValueKind is JsonValueKind.True or JsonValueKind.False);
        return value.GetBoolean();
    }

    private static void ValidateDuplicateProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                Require(names.Add(property.Name));
                ValidateDuplicateProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in value.EnumerateArray())
                ValidateDuplicateProperties(element);
        }
    }

    private static void Require(bool valid)
    {
        if (!valid)
            throw new InvalidOperationException(ErrorMessage);
    }
}
