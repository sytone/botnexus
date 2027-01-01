using System.Text.Json.Nodes;
using BotNexus.Agent.Providers.Copilot.Discovery;

namespace BotNexus.Agent.Providers.Copilot.Tests.Discovery;

public sealed class CopilotMetadataTests
{
    private const string Valid = """
        {"models":{"object":"list","data":[{"id":"synthetic-model","capabilities":{"limits":{"max_context_window_tokens":32000,"max_output_tokens":4096,"max_prompt_tokens":28000},"supports":{"adaptive_thinking":true,"reasoning_effort":["low","medium"],"streaming":true,"tool_calls":true,"vision":false,"parallel_tool_calls":true}},"supported_endpoints":["/v1/messages"]}]},"auto":{"default_tier":"balance","tiers":[{"id":"balance","type":"auto","tier_level":"standard","status":{"enabled":true,"tier_picker_enabled":true}}]}}
        """;

    [Fact]
    public void Parse_QualifiedEnvelope_ProjectsOrdinaryModelAndFusionStandard()
    {
        var result = CopilotMetadataParser.Parse(Valid);
        var model = result.Models.Data.ShouldNotBeNull().ShouldHaveSingleItem();
        model.Id.ShouldBe("synthetic-model");
        result.FusionModelIds.ShouldBe(["copilot-fusion-standard"]);
        CopilotModelDiscoveryProvider.ProjectModels(result.Models, "https://api.individual.githubcopilot.com")
            .ShouldHaveSingleItem().Api.ShouldBe("github-copilot-messages");
        CopilotModelDiscoveryProvider.ProjectModels(result, "https://api.individual.githubcopilot.com")
            .Select(projected => projected.Api).ShouldBe(["github-copilot-messages", "github-copilot-fusion"]);
    }

    [Theory]
    [InlineData("models-array")]
    [InlineData("models-data-object")]
    [InlineData("models-object-number")]
    [InlineData("tiers-object")]
    [InlineData("default-tier-number")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-tier")]
    [InlineData("bad-limit")]
    [InlineData("prompt-over-context")]
    [InlineData("bad-support")]
    [InlineData("bad-endpoints")]
    [InlineData("blank-id")]
    public void Parse_MalformedRequiredSchema_Denies(string mutation)
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        var models = root["models"].ShouldBeOfType<JsonObject>();
        var data = models["data"].ShouldBeOfType<JsonArray>();
        var model = data[0].ShouldBeOfType<JsonObject>();
        var auto = root["auto"].ShouldBeOfType<JsonObject>();
        var tiers = auto["tiers"].ShouldBeOfType<JsonArray>();
        var capabilities = model["capabilities"].ShouldBeOfType<JsonObject>();
        switch (mutation)
        {
            case "models-array": root["models"] = data.DeepClone(); break;
            case "models-data-object": models["data"] = new JsonObject(); break;
            case "models-object-number": models["object"] = 1; break;
            case "tiers-object": auto["tiers"] = new JsonObject(); break;
            case "default-tier-number": auto["default_tier"] = 1; break;
            case "duplicate-id": data.Add(model.DeepClone()); break;
            case "duplicate-tier": tiers.Add(tiers[0]?.DeepClone()); break;
            case "bad-limit": capabilities["limits"].ShouldBeOfType<JsonObject>()["max_output_tokens"] = "4096"; break;
            case "prompt-over-context": capabilities["limits"].ShouldBeOfType<JsonObject>()["max_prompt_tokens"] = 40000; break;
            case "bad-support": capabilities["supports"].ShouldBeOfType<JsonObject>()["streaming"] = "true"; break;
            case "bad-endpoints": model["supported_endpoints"] = "/v1/messages"; break;
            case "blank-id": model["id"] = " "; break;
        }
        Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(root.ToJsonString()))
            .Message.ShouldBe("Copilot metadata response is incompatible.");
    }

    [Theory]
    [InlineData("enabled", false)]
    [InlineData("tier_picker_enabled", false)]
    [InlineData("enabled", null)]
    [InlineData("tier_picker_enabled", null)]
    public void Parse_DisabledOrAbsentTierStatus_IsNotEligible(string field, bool? value)
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        var auto = root["auto"].ShouldBeOfType<JsonObject>();
        var tiers = auto["tiers"].ShouldBeOfType<JsonArray>();
        var status = tiers[0].ShouldBeOfType<JsonObject>()["status"].ShouldBeOfType<JsonObject>();
        if (value is null) status.Remove(field);
        else status[field] = value.Value;
        CopilotMetadataParser.Parse(root.ToJsonString()).FusionModelIds.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("id", "unknown")]
    [InlineData("type", "fusion")]
    [InlineData("tier_level", "high")]
    public void Parse_UnknownTier_IsNotEligible(string field, string value)
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        var auto = root["auto"].ShouldBeOfType<JsonObject>();
        var tiers = auto["tiers"].ShouldBeOfType<JsonArray>();
        tiers[0].ShouldBeOfType<JsonObject>()[field] = value;
        CopilotMetadataParser.Parse(root.ToJsonString()).FusionModelIds.ShouldBeEmpty();
    }

    [Fact]
    public void Parse_HydrafusionTiers_ProjectFusionHighAndMaxInTierOrder()
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        var tiers = root["auto"].ShouldBeOfType<JsonObject>()["tiers"].ShouldBeOfType<JsonArray>();
        tiers.Insert(0, Tier("hydrafusion-max", "fusion", "max", enabled: true));
        tiers.Add(Tier("hydrafusion", "fusion", "high", enabled: true));
        tiers.Add(Tier("hydrafusion-ultra", "fusion", "ultra", enabled: true));

        var result = CopilotMetadataParser.Parse(root.ToJsonString());

        result.FusionModelIds.ShouldBe(["copilot-fusion-standard", "copilot-fusion-high", "copilot-fusion-max"]);
        CopilotModelDiscoveryProvider.ProjectModels(result, "https://api.individual.githubcopilot.com")
            .Where(model => model.Api == "github-copilot-fusion")
            .Select(model => model.Name)
            .ShouldBe(["Copilot Fusion (Standard)", "Copilot Fusion (High)", "Copilot Fusion (Max)"]);

        CopilotModelDiscoveryProvider.ProjectModels(result, "https://copilot-api.contoso.ghe.com", "tenant",
                CopilotAuthority.From("contoso.ghe.com"))
            .Where(model => model.Api == "github-copilot-fusion")
            .Select(model => model.Id).ShouldBe(["copilot-fusion-standard"]);

        tiers.Clear();
        tiers.Add(Tier("hydrafusion", "fusion", "high", enabled: false));
        tiers.Add(Tier("hydrafusion-max", "auto", "max", enabled: true));
        CopilotMetadataParser.Parse(root.ToJsonString()).FusionModelIds.ShouldBeEmpty();
    }

    private static JsonObject Tier(string id, string type, string level, bool enabled) => new()
    {
        ["id"] = id,
        ["type"] = type,
        ["tier_level"] = level,
        ["status"] = new JsonObject { ["enabled"] = enabled, ["tier_picker_enabled"] = true }
    };

    [Fact]
    public void Parse_DuplicateJsonProperty_RejectsWithoutLeakingProperty()
    {
        var json = Valid.Replace("\"object\":\"list\"", "\"object\":\"list\",\"object\":\"PRIVATE-MARKER\"", StringComparison.Ordinal);
        Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(json))
            .ToString().ShouldNotContain("PRIVATE-MARKER");
    }

    [Fact]
    public void Parse_UnknownNestedDescriptors_AreNotDiscovered()
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        root["extra"] = root["models"]?.DeepClone();
        root["models"].ShouldBeOfType<JsonObject>()["data"].ShouldBeOfType<JsonArray>().Clear();
        var result = CopilotMetadataParser.Parse(root.ToJsonString());
        result.Models.Data.ShouldNotBeNull().ShouldBeEmpty();
        CopilotModelDiscoveryProvider.ProjectModels(result, "https://api.individual.githubcopilot.com").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{PRIVATE-MARKER")]
    [InlineData("null")]
    [InlineData("{}")]
    public void Parse_InvalidJson_FailsSafely(string json)
    {
        var error = Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(json));
        error.Message.ShouldBe("Copilot metadata response is incompatible.");
        error.InnerException.ShouldBeNull();
    }

    [Fact]
    public void Parse_OversizedResponse_Denies()
    {
        Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(new string(' ', 16 * 1024 * 1024 + 1)));
    }

    [Theory]
    [InlineData("models", 4097)]
    [InlineData("tiers", 65)]
    public void Parse_OverLimitCollections_Deny(string field, int count)
    {
        var root = JsonNode.Parse(Valid).ShouldBeOfType<JsonObject>();
        var array = field == "models"
            ? root["models"].ShouldBeOfType<JsonObject>()["data"].ShouldBeOfType<JsonArray>()
            : root["auto"].ShouldBeOfType<JsonObject>()["tiers"].ShouldBeOfType<JsonArray>();
        var template = array[0].ShouldNotBeNull().DeepClone();
        array.Clear();
        for (var index = 0; index < count; index++)
        {
            var item = template.DeepClone().ShouldBeOfType<JsonObject>();
            item["id"] = "synthetic-" + index;
            array.Add(item);
        }
        Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(root.ToJsonString()));
    }

    [Fact]
    public void Parse_ExcessiveUnknownDepth_Denies()
    {
        var json = Valid[..^1] + ",\"unknown\":" + new string('[', 33) + "0" + new string(']', 33) + "}";
        Should.Throw<InvalidOperationException>(() => CopilotMetadataParser.Parse(json));
    }

    [Fact]
    public void Mapping_EmptyAdvertisedEndpoints_DeniesWhileMissingLegacyEndpointsStillWork()
    {
        CopilotModelDiscoveryProvider.ResolveApiFormat("claude-sonnet-4.6", "claude", "Anthropic", []).ShouldBeNull();
        CopilotModelDiscoveryProvider.ResolveApiFormat("claude-sonnet-4.6", "claude", "Anthropic", null).ShouldBe("github-copilot-messages");
        CopilotModelDiscoveryProvider.MapToLlmModel(new CopilotModelInfo { Id = "claude-sonnet-4.6", SupportedEndpoints = [] }).ShouldBeNull();
    }
}
