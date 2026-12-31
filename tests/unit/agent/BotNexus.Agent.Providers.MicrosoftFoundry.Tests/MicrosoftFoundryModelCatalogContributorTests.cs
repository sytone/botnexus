using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.MicrosoftFoundry.Tests;

public sealed class MicrosoftFoundryModelCatalogContributorTests
{
    private const string Endpoint = "https://example.services.ai.azure.com/openai/v1/";

    [Fact]
    public void RegisterCatalog_DeclaredDeployments_AreServedByTheFoundryTransportAtTheInstanceEndpoint()
    {
        var registry = new ModelRegistry();

        new MicrosoftFoundryModelCatalogContributor().RegisterCatalog(Context(registry, Instance("azure-foundry")));

        var model = registry.GetModels("azure-foundry").ShouldHaveSingleItem();
        model.Id.ShouldBe("deployment-a");
        model.Api.ShouldBe(MicrosoftFoundryApiProviderContributor.ProviderApi);
        model.Provider.ShouldBe("azure-foundry");
        model.BaseUrl.ShouldBe("https://example.services.ai.azure.com/openai/v1");
        model.ContextWindow.ShouldBe(64_000);
    }

    [Fact]
    public void RegisterCatalog_DisabledOrForeignInstances_RegisterNothing()
    {
        var registry = new ModelRegistry();

        new MicrosoftFoundryModelCatalogContributor().RegisterCatalog(Context(
            registry,
            Instance("disabled") with { Enabled = false },
            Instance("other") with { Type = "openai" }));

        registry.GetProviders().ShouldBeEmpty();
    }

    [Fact]
    public void RegisterCatalog_OneMisconfiguredInstance_FailsBeforeAnyDeploymentRegisters()
    {
        var registry = new ModelRegistry();

        Should.Throw<InvalidOperationException>(() => new MicrosoftFoundryModelCatalogContributor().RegisterCatalog(Context(
                registry,
                Instance("azure-foundry"),
                Instance("insecure") with { BaseUrl = "http://example.services.ai.azure.com/openai/v1" })))
            .Message.ShouldContain("insecure");
        registry.GetProviders().ShouldBeEmpty();
    }

    private static ModelCatalogContext Context(ModelRegistry registry, params ConfiguredProviderInstance[] instances)
        => new(registry, instances, new NoEndpointOverrides()) { ConfiguredModels = new DeclaredModels() };

    private static ConfiguredProviderInstance Instance(string name)
        => new(name, MicrosoftFoundryApiProviderContributor.ProviderType, true, null, Endpoint)
        {
            ChatApi = MicrosoftFoundryApiProviderContributor.ProviderApi,
        };

    // Mirrors the host projection: the operator's API and base URL, which the contributor must replace.
    private sealed class DeclaredModels : IConfiguredModelSource
    {
        public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName) =>
        [
            new LlmModel("deployment-a", "deployment-a", "operator-api", instanceName, "operator-base-url", false, ["text"], new ModelCost(0, 0, 0, 0), 64_000, 8_000),
        ];
    }

    private sealed class NoEndpointOverrides : IProviderEndpointResolver
    {
        public string? GetApiEndpoint(string provider) => null;
    }
}
