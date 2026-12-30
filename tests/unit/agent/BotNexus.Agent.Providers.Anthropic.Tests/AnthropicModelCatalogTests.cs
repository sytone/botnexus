using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Anthropic.Tests;

/// <summary>
/// The direct Anthropic built-in catalogue and its <see cref="IModelCatalogContributor"/>, owned by the
/// Anthropic package (#5286). The catalogue cases moved here unchanged from the core
/// <c>BuiltInModels</c> tests when the catalogue left core.
/// </summary>
public sealed class AnthropicModelCatalogTests
{
    private static ModelRegistry BuildRegistry()
    {
        var registry = new ModelRegistry();
        AnthropicModelCatalog.Register(registry);
        return registry;
    }

    [Fact]
    public void Register_RegistersCurrentDatedAnthropicModels()
    {
        var models = BuildRegistry().GetModels("anthropic");

        // Ids are exact and dated, and a retired one fails with a 404 at send time rather than
        // at save time. claude-sonnet-4-20250514 was retired outright, and the opus 4.5 entry
        // carried the wrong release date (-20250929 for a -20251101 release).
        models.ShouldContain(model => model.Id == "claude-sonnet-5");
        models.ShouldContain(model => model.Id == "claude-opus-4-5-20251101");
        models.ShouldContain(model => model.Id.StartsWith("claude-sonnet-4", StringComparison.Ordinal));
    }

    [Fact]
    public void Register_ModelsHaveKeyFieldsAndTheDirectHost()
    {
        var models = BuildRegistry().GetModels("anthropic");

        models.ShouldNotBeEmpty();
        models.ShouldAllBe(model =>
            !string.IsNullOrWhiteSpace(model.Id) &&
            model.ContextWindow > 0 &&
            model.MaxTokens > 0 &&
            model.BaseUrl == "https://api.anthropic.com");
    }

    [Fact]
    public void LongContextClaude_OffersSelectableTwoHundredKAndOneMillion()
    {
        // Sonnet 4.5 is the current dated Sonnet that advertises the 1M window.
        var sonnet = BuildRegistry().GetModel("anthropic", "claude-sonnet-4-5-20250929");

        sonnet.ShouldNotBeNull();
        sonnet.SupportsExtendedContextWindow.ShouldBeTrue();
        var sizes = ModelRegistry.GetSupportedContextSizes(sonnet);
        sizes.ShouldContain(200000);
        sizes.ShouldContain(1000000);
    }

    [Fact]
    public void HaikuShortContext_OffersTwoHundredKOnly()
    {
        var haiku = BuildRegistry().GetModel("anthropic", "claude-haiku-4-5-20251001");

        haiku.ShouldNotBeNull();
        haiku.SupportsExtendedContextWindow.ShouldBeFalse();
        ModelRegistry.GetSupportedContextSizes(haiku).ShouldBe([200000]);
    }

    [Fact]
    public void Contributor_RegistersTheCatalogueAfterCopilotPrecedence()
    {
        var contributor = new AnthropicModelCatalogContributor();
        var registry = new ModelRegistry();

        contributor.RegisterCatalog(new ModelCatalogContext(registry, [], new FakeProviderHost { Endpoint = _ => "https://ignored.example" }));

        contributor.Precedence.ShouldBe(100);
        registry.GetProviders().ShouldBe(["anthropic"]);
        registry.GetModels("anthropic").ShouldAllBe(m => m.BaseUrl == "https://api.anthropic.com");
    }

    [Fact]
    public async Task Contributor_DiscoveryUsesTheDefaultClientAndTheAnthropicCredential()
    {
        var requestedClients = new List<string>();
        var requestedKeys = new List<string>();
        using var http = new HttpClient();

        var discoveries = new AnthropicModelCatalogContributor().CreateDiscoveryProviders(new ModelDiscoveryContext(
            [],
            FakeProviderHost.Empty,
            new FakeProviderHost
            {
                ApiKey = provider =>
                {
                    requestedKeys.Add(provider);
                    return null;
                },
            },
            name =>
            {
                requestedClients.Add(name);
                return http;
            },
            NullLoggerFactory.Instance));

        (await discoveries.Single().DiscoverModelsAsync()).ShouldBeNull();
        requestedClients.ShouldBe([ModelDiscoveryContext.DefaultHttpClientName]);
        requestedKeys.ShouldBe(["anthropic"]);
    }
}
