using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// The GitHub Copilot built-in catalogue, owned by the Copilot package (#5286). These cases moved
/// here unchanged from the core <c>BuiltInModels</c> tests when the catalogue left core.
/// </summary>
public sealed class CopilotModelCatalogTests
{
    private const string Canonical = "github-copilot";
    private const string EnterpriseEndpoint = "https://api.enterprise.githubcopilot.com";
    private const string IndividualEndpoint = "https://api.individual.githubcopilot.com";

    private static readonly string[] Gpt56Generation =
    [
        "gpt-5.5",
        "gpt-5.6",
        "gpt-5.6-luna",
        "gpt-5.6-sol",
        "gpt-5.6-terra",
    ];

    private static readonly string[] Gpt6Fallbacks =
    [
        "gpt-6-astra",
        "gpt-6-luna",
        "gpt-6-sol",
    ];

    /// <summary>The full thinking ladder discovery reports for the 5.5/5.6 generation (#3229).</summary>
    private static readonly ThinkingLevel[] FullThinkingLadder =
    [
        ThinkingLevel.Minimal,
        ThinkingLevel.Low,
        ThinkingLevel.Medium,
        ThinkingLevel.High,
        ThinkingLevel.ExtraHigh,
        ThinkingLevel.Max,
    ];

    /// <summary>The context window discovery reports for the 5.5/5.6 generation.</summary>
    private const int DiscoveredContextWindow = 922000;

    private static ModelRegistry BuildRegistry(Func<string, string?>? endpointResolver = null)
    {
        var registry = new ModelRegistry();
        CopilotModelCatalog.RegisterInstance(registry, Canonical, endpointResolver);
        return registry;
    }

    [Fact]
    public void RegisterInstance_RegistersCopilotModelsWithRequiredFields()
    {
        var models = BuildRegistry().GetModels(Canonical);

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(model =>
            !string.IsNullOrWhiteSpace(model.Id) &&
            model.ContextWindow > 0 &&
            model.MaxTokens > 0);
        models.ShouldContain(model => model.Id == "claude-sonnet-4.6");
    }

    [Fact]
    public void RegisterInstance_RegistersUnderTheGivenInstanceKeyOnly()
    {
        var registry = new ModelRegistry();

        CopilotModelCatalog.RegisterInstance(registry, "work-copilot");

        registry.GetProviders().ShouldBe(["work-copilot"]);
        registry.GetModels("work-copilot").Select(m => m.Provider).Distinct().ShouldBe(["work-copilot"]);
    }

    // #1639: the Copilot LlmModel is born with the CORRECT host (enterprise vs individual), resolved
    // at registration, so no consumer has to patch model.BaseUrl afterwards.
    [Fact]
    public void RegisterInstance_EnterpriseResolver_CopilotModelsCarryEnterpriseHost()
    {
        var models = BuildRegistry(provider => provider == Canonical ? EnterpriseEndpoint : null).GetModels(Canonical);

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(m => m.BaseUrl == EnterpriseEndpoint);
    }

    [Fact]
    public void RegisterInstance_NoResolver_CopilotModelsCarryIndividualHost()
    {
        var models = BuildRegistry().GetModels(Canonical);

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(m => m.BaseUrl == IndividualEndpoint);
    }

    [Fact]
    public void RegisterInstance_NullEndpointFromResolver_FallsBackToIndividualHost()
    {
        var models = BuildRegistry(_ => null).GetModels(Canonical);

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(m => m.BaseUrl == IndividualEndpoint);
    }

    [Fact]
    public void RegisterInstance_WhitespaceEndpointFromResolver_FallsBackToIndividualHost()
    {
        BuildRegistry(_ => "   ").GetModels(Canonical).ShouldAllBe(m => m.BaseUrl == IndividualEndpoint);
    }

    [Fact]
    public void CorrectedClaudeModels_AreTwoHundredK_NotOneMillion()
    {
        var registry = BuildRegistry();

        // These three registrations previously hardcoded 1000000, which is wrong: Copilot caps
        // Claude at 200K. The invariant that matters is "no 1M on Copilot".
        foreach (var id in new[] { "claude-opus-4.6", "claude-opus-4.8", "claude-sonnet-4.6" })
        {
            var model = registry.GetModel(Canonical, id);
            model.ShouldNotBeNull();
            model.ContextWindow.ShouldBe(200000);
        }
    }

    [Fact]
    public void ClaudeModels_NeverOfferOneMillionContextSize()
    {
        var claude = BuildRegistry().GetModels(Canonical)
            .Where(model => model.Id.StartsWith("claude-", StringComparison.Ordinal))
            .ToList();

        claude.ShouldNotBeEmpty();
        foreach (var model in claude)
            ModelRegistry.GetSupportedContextSizes(model).ShouldNotContain(1000000);
    }

    [Fact]
    public void ClaudeModels_DoNotAdvertiseExtendedContext()
    {
        BuildRegistry().GetModels(Canonical)
            .Where(model => model.Id.StartsWith("claude-", StringComparison.Ordinal))
            .ShouldAllBe(model => !model.SupportsExtendedContextWindow);
    }

    [Fact]
    public void ClaudeOpus48_IsTwoHundredK_NotOneMillion()
    {
        var opus = BuildRegistry().GetModel(Canonical, "claude-opus-4.8");

        opus.ShouldNotBeNull();
        opus.ContextWindow.ShouldBe(200000);
        opus.SupportsExtendedContextWindow.ShouldBeFalse();
        ModelRegistry.GetSupportedContextSizes(opus).ShouldBe([200000]);
    }

    // #3229: the 5.5/5.6 generation must be built in, reporting the SAME thinking levels and
    // context sizes the live discovery overlay reports, so built-in and discovered entries agree.
    [Fact]
    public void RegistersTheGpt56Generation()
    {
        var registry = BuildRegistry();

        foreach (var id in Gpt56Generation)
        {
            registry.GetModel(Canonical, id).ShouldNotBeNull(
                $"'{id}' must be a built-in so it resolves without a discovery call (#3229)");
        }
    }

    [Fact]
    public void Gpt56Generation_ContextWindow_MatchesDiscoveredNineTwoTwoK()
    {
        var registry = BuildRegistry();

        foreach (var id in Gpt56Generation)
        {
            var model = registry.GetModel(Canonical, id);
            model.ShouldNotBeNull();
            model.ContextWindow.ShouldBe(
                DiscoveredContextWindow,
                $"'{id}' must report the same context window the discovery overlay reports for it");
            ModelRegistry.GetSupportedContextSizes(model).ShouldBe([DiscoveredContextWindow]);
        }
    }

    [Fact]
    public void RegistersTheGpt6Generation()
    {
        var registry = BuildRegistry();

        foreach (var id in Gpt6Fallbacks)
        {
            var model = registry.GetModel(Canonical, id);
            model.ShouldNotBeNull($"'{id}' must remain available when discovery is unavailable");
            model.Api.ShouldBe("github-copilot-responses");
            model.ContextWindow.ShouldBe(922000);
            model.MaxTokens.ShouldBe(128000);
            model.Input.ShouldBe(["text", "image"]);
        }
    }

    [Fact]
    public void Gpt6Sol_PreservesFullReasoningLadder()
    {
        var model = BuildRegistry().GetModel(Canonical, "gpt-6-sol");

        model.ShouldNotBeNull();
        model.Reasoning.ShouldBeTrue();
        model.SupportsExtraHighThinking.ShouldBeTrue();
        ModelRegistry.GetSupportedThinkingLevels(model).ShouldBe(FullThinkingLadder);
    }

    [Fact]
    public void Gpt56Generation_ThinkingLevels_MatchDiscoveredFullLadder()
    {
        var registry = BuildRegistry();

        foreach (var id in Gpt56Generation)
        {
            var model = registry.GetModel(Canonical, id);
            model.ShouldNotBeNull();
            model.Reasoning.ShouldBeTrue($"'{id}' is a reasoning model per the discovery overlay");
            model.SupportsExtraHighThinking.ShouldBeTrue($"'{id}' advertises xhigh/max per the discovery overlay");
            ModelRegistry.GetSupportedThinkingLevels(model).ShouldBe(FullThinkingLadder);
        }
    }
}
