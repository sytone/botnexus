using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.OpenAI.Tests;

/// <summary>
/// The direct OpenAI built-in catalogue and its <see cref="IModelCatalogContributor"/>, owned by the
/// OpenAI package (#5286). The catalogue cases moved here unchanged from the core
/// <c>BuiltInModels</c> tests when the catalogue left core.
/// </summary>
public sealed class OpenAIModelCatalogTests
{
    private static ModelRegistry BuildRegistry()
    {
        var registry = new ModelRegistry();
        OpenAIModelCatalog.Register(registry);
        return registry;
    }

    [Fact]
    public void Register_RegistersOpenAIDirectModels()
    {
        var models = BuildRegistry().GetModels("openai");

        models.ShouldContain(model => model.Id == "gpt-4.1");
        models.ShouldContain(model => model.Id == "gpt-4o");
    }

    [Fact]
    public void Register_ModelsHaveKeyFieldsAndTheDirectHost()
    {
        var models = BuildRegistry().GetModels("openai");

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(model =>
            !string.IsNullOrWhiteSpace(model.Id) &&
            model.ContextWindow > 0 &&
            model.MaxTokens > 0 &&
            model.BaseUrl == "https://api.openai.com/v1");
    }

    [Fact]
    public void Contributor_RegistersTheCatalogueAfterCopilotAndAnthropic_WithNoDiscovery()
    {
        var contributor = new OpenAIModelCatalogContributor();
        var registry = new ModelRegistry();

        contributor.RegisterCatalog(new ModelCatalogContext(registry, [], new FakeProviderHost { Endpoint = _ => "https://ignored.example" }));

        contributor.Precedence.ShouldBe(200);
        registry.GetProviders().ShouldBe(["openai"]);
        registry.GetModels("openai").ShouldAllBe(m => m.BaseUrl == "https://api.openai.com/v1");
        contributor.CreateDiscoveryProviders(new ModelDiscoveryContext(
            [],
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            _ => throw new InvalidOperationException("OpenAI has no discovery overlay."),
            NullLoggerFactory.Instance)).ShouldBeEmpty();
    }
}
