using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Core.Tests.Registry;

public class ModelRegistryTests : IDisposable
{
    private readonly ModelRegistry _registry = new();

    public ModelRegistryTests()
    {
        _registry.Clear();
    }

    public void Dispose()
    {
        _registry.Clear();
    }

    private static LlmModel MakeModel(string id = "test-model", string provider = "test",
        string api = "test-api", decimal inputCost = 1.0m, decimal outputCost = 2.0m, bool supportsExtraHighThinking = false) => new(
        Id: id,
        Name: id,
        Api: api,
        Provider: provider,
        BaseUrl: "https://example.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(inputCost, outputCost, 0, 0),
        ContextWindow: 4096,
        MaxTokens: 1024,
        SupportsExtraHighThinking: supportsExtraHighThinking);

    [Fact]
    public void ProviderAlias_ResolvesLookupsToTheCanonicalKey()
    {
        var model = MakeModel(provider: "canonical");
        _registry.Register("canonical", model);
        _registry.ReplaceProviderAliases(new Dictionary<string, string> { ["short"] = "canonical" });

        _registry.GetModel("SHORT", model.Id).ShouldBe(model);
        _registry.GetModels("short").ShouldBe([model]);
        _registry.ResolveProviderKey("Short").ShouldBe("canonical");
        _registry.ResolveProviderKey("other").ShouldBe("other");
    }

    [Fact]
    public void GetProviderKeys_NamesTheCanonicalKeyAndEveryAlias_FromAnyOfThem()
    {
        _registry.ReplaceProviderAliases(new Dictionary<string, string> { ["short"] = "canonical", ["legacy"] = "canonical" });

        _registry.GetProviderKeys("SHORT").ShouldBe(["canonical", "legacy", "short"]);
        _registry.GetProviderKeys("canonical").ShouldBe(["canonical", "legacy", "short"]);
        _registry.GetProviderKeys("other").ShouldBe(["other"]);
    }

    [Fact]
    public void RemoveBaseRegistrations_ForgetsOnlyThatProvidersCatalogue_AndKeepsItsPrecedence()
    {
        var stale = MakeModel("shared", provider: "first");
        var other = MakeModel("shared", provider: "second");
        var owned = MakeModel("owned", provider: "first");
        _registry.Register("first", stale);
        _registry.Register("second", other);
        _registry.ReplaceOwnedRegistrations("operator", [new ModelRegistration("first", owned)]);

        _registry.RemoveBaseRegistrations("FIRST");

        _registry.GetModel("first", "shared").ShouldBeNull();
        _registry.GetModel("first", "owned").ShouldBe(owned);
        _registry.FindModel("shared").ShouldBe(other);

        var replacement = MakeModel("shared", provider: "first");
        _registry.Register("first", replacement);
        _registry.GetProviders().ShouldBe(["first", "second"]);
        _registry.FindModel("shared").ShouldBe(replacement);
    }

    [Fact]
    public void ProviderAlias_IsNotBuiltIn_AndIsRemovedByClear()
    {
        var model = MakeModel(provider: "canonical");
        _registry.Register("canonical", model);

        _registry.GetModel("short", model.Id).ShouldBeNull();

        _registry.ReplaceProviderAliases(new Dictionary<string, string> { ["short"] = "canonical" });
        _registry.Clear();
        _registry.Register("canonical", model);

        _registry.GetModel("short", model.Id).ShouldBeNull();
    }

    [Fact]
    public void ReplaceProviderAliases_DropsAliasesTheReplacementNoLongerClaims()
    {
        var model = MakeModel(provider: "canonical");
        _registry.Register("canonical", model);
        _registry.ReplaceProviderAliases(new Dictionary<string, string> { ["short"] = "canonical", ["old"] = "canonical" });

        _registry.ReplaceProviderAliases(new Dictionary<string, string> { ["short"] = "canonical" });

        _registry.GetModel("short", model.Id).ShouldBe(model);
        _registry.GetModel("old", model.Id).ShouldBeNull();
        _registry.ReplaceProviderAliases(new Dictionary<string, string>());
        _registry.ResolveProviderKey("short").ShouldBe("short");
    }

    [Fact]
    public void GetSupportedThinkingLevels_NonReasoningModel_IsEmpty()
    {
        var model = MakeModel(supportsExtraHighThinking: false) with { Reasoning = false };

        var levels = ModelRegistry.GetSupportedThinkingLevels(model);

        levels.ShouldBeEmpty();
    }

    [Fact]
    public void GetSupportedThinkingLevels_ReasoningWithoutExtraHigh_ExcludesExtraHighAndMax()
    {
        var model = MakeModel(supportsExtraHighThinking: false) with { Reasoning = true };

        var levels = ModelRegistry.GetSupportedThinkingLevels(model);

        levels.ShouldContain(ThinkingLevel.Minimal);
        levels.ShouldContain(ThinkingLevel.High);
        levels.ShouldNotContain(ThinkingLevel.ExtraHigh);
        levels.ShouldNotContain(ThinkingLevel.Max);
    }

    [Fact]
    public void GetSupportedThinkingLevels_ExtraHighCapable_IncludesExtraHighAndMax()
    {
        var model = MakeModel(supportsExtraHighThinking: true) with { Reasoning = true };

        var levels = ModelRegistry.GetSupportedThinkingLevels(model);

        levels.ShouldContain(ThinkingLevel.ExtraHigh);
        levels.ShouldContain(ThinkingLevel.Max);
    }

    [Fact]
    public void Register_AndRetrieve_ReturnsModel()
    {
        var model = MakeModel();
        _registry.Register("test", model);

        var result = _registry.GetModel("test", "test-model");

        result.ShouldNotBeNull();
        result!.Id.ShouldBe("test-model");
    }

    [Fact]
    public void GetModel_UnknownProvider_ReturnsNull()
    {
        var result = _registry.GetModel("nonexistent", "test-model");

        result.ShouldBeNull();
    }

    [Fact]
    public void GetModel_UnknownModelId_ReturnsNull()
    {
        var model = MakeModel();
        _registry.Register("test", model);

        var result = _registry.GetModel("test", "nonexistent");

        result.ShouldBeNull();
    }

    [Fact]
    public void GetProviders_ReturnsRegisteredNames()
    {
        _registry.Register("provider-a", MakeModel("m1"));
        _registry.Register("provider-b", MakeModel("m2"));

        var providers = _registry.GetProviders();

        providers.ShouldContain("provider-a");
        providers.ShouldContain("provider-b");
    }

    [Fact]
    public void GetModels_ReturnsAllModelsForProvider()
    {
        _registry.Register("prov", MakeModel("m1"));
        _registry.Register("prov", MakeModel("m2"));

        var models = _registry.GetModels("prov");

        models.Count().ShouldBe(2);
    }

    [Fact]
    public void GetModels_UnknownProvider_ReturnsEmpty()
    {
        var models = _registry.GetModels("unknown");

        models.ShouldBeEmpty();
    }

    [Fact]
    public void ReplaceOwnedRegistrations_SwapsTheCompleteOverlayAtomically()
    {
        _registry.Register("built-in", MakeModel("stable", "built-in"));

        _registry.ReplaceOwnedRegistrations("platform-config",
        [
            new ModelRegistration("first", MakeModel("model-a", "first")),
            new ModelRegistration("second", MakeModel("model-b", "second"))
        ]);

        _registry.GetModel("first", "model-a").ShouldNotBeNull();
        _registry.GetModel("second", "model-b").ShouldNotBeNull();

        _registry.ReplaceOwnedRegistrations("platform-config",
        [
            new ModelRegistration("first", MakeModel("model-c", "first"))
        ]);

        _registry.GetModel("first", "model-a").ShouldBeNull();
        _registry.GetModel("first", "model-c").ShouldNotBeNull();
        _registry.GetModel("second", "model-b").ShouldBeNull();
        _registry.GetModel("built-in", "stable").ShouldNotBeNull();
    }

    [Fact]
    public void ReplaceOwnedRegistrations_RemovingOverrideRevealsBaseRegistration()
    {
        var baseModel = MakeModel("shared", "provider", api: "base-api");
        var configuredModel = MakeModel("shared", "provider", api: "configured-api");
        _registry.Register("provider", baseModel);

        _registry.ReplaceOwnedRegistrations("platform-config",
        [
            new ModelRegistration("provider", configuredModel)
        ]);

        _registry.GetModel("provider", "shared")!.Api.ShouldBe("configured-api");

        _registry.ReplaceOwnedRegistrations("platform-config", []);

        _registry.GetModel("provider", "shared")!.Api.ShouldBe("base-api");
    }

    [Fact]
    public void CalculateCost_ComputesCorrectly()
    {
        var model = MakeModel(inputCost: 3.0m, outputCost: 15.0m);
        var usage = new Usage
        {
            Input = 1000,
            Output = 500,
            CacheRead = 0,
            CacheWrite = 0,
            TotalTokens = 1500
        };

        var cost = ModelRegistry.CalculateCost(model, usage);

        cost.Input.ShouldBe(1000 * 3.0m / 1_000_000m);
        cost.Output.ShouldBe(500 * 15.0m / 1_000_000m);
        cost.Total.ShouldBe(cost.Input + cost.Output);
    }

    [Fact]
    public void SupportsExtraHigh_WhenModelSupportsExtraHighThinking_ReturnsTrue()
    {
        var model = MakeModel(supportsExtraHighThinking: true);

        var result = ModelRegistry.SupportsExtraHigh(model);

        result.ShouldBeTrue();
    }

    [Fact]
    public void SupportsExtraHigh_WhenModelDoesNotSupportExtraHighThinking_ReturnsFalse()
    {
        var model = MakeModel(supportsExtraHighThinking: false);

        var result = ModelRegistry.SupportsExtraHigh(model);

        result.ShouldBeFalse();
    }

    [Fact]
    public void SupportsExtraHigh_IgnoresReasoningFlagAndUsesModelCapability_ReturnsTrue()
    {
        var model = MakeModel(supportsExtraHighThinking: true) with { Reasoning = false };

        var result = ModelRegistry.SupportsExtraHigh(model);

        result.ShouldBeTrue();
    }

    [Fact]
    public void ModelsAreEqual_SameIdentity_ReturnsTrue()
    {
        var first = MakeModel();
        var second = first with { Cost = new ModelCost(10, 20, 0, 0) };

        var result = ModelRegistry.ModelsAreEqual(first, second);

        result.ShouldBeTrue();
    }

    [Fact]
    public void ModelsAreEqual_DifferentId_ReturnsFalse()
    {
        var first = MakeModel(id: "model-a");
        var second = MakeModel(id: "model-b");

        var result = ModelRegistry.ModelsAreEqual(first, second);

        result.ShouldBeFalse();
    }

    [Fact]
    public void ModelsAreEqual_DifferentProvider_ReturnsFalse()
    {
        var first = MakeModel(provider: "provider-a");
        var second = MakeModel(provider: "provider-b");

        var result = ModelRegistry.ModelsAreEqual(first, second);

        result.ShouldBeFalse();
    }

    [Fact]
    public void ModelsAreEqual_DifferentBaseUrl_ReturnsTrue()
    {
        var first = MakeModel() with { BaseUrl = "https://a.example.com" };
        var second = MakeModel() with { BaseUrl = "https://b.example.com" };

        var result = ModelRegistry.ModelsAreEqual(first, second);

        result.ShouldBeTrue();
    }

    [Fact]
    public void ModelsAreEqual_DifferentCase_ReturnsFalse()
    {
        var first = MakeModel(id: "GPT-5", provider: "OpenAI");
        var second = MakeModel(id: "gpt-5", provider: "openai");

        var result = ModelRegistry.ModelsAreEqual(first, second);

        result.ShouldBeFalse();
    }
}
