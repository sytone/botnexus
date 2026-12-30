using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.IntegrationMock.Tests;

/// <summary>
/// The integration-mock <see cref="IModelCatalogContributor"/> (#5286): it registers the mock
/// catalogue under its own key, after the vendor catalogues, and has no discovery overlay.
/// </summary>
public sealed class IntegrationMockModelCatalogContributorTests
{
    [Fact]
    public void RegisterCatalog_RegistersTheMockCatalogueUnderItsOwnKey()
    {
        var contributor = new IntegrationMockModelCatalogContributor();
        var registry = new ModelRegistry();

        contributor.RegisterCatalog(new ModelCatalogContext(registry, [], new FakeProviderHost { Endpoint = _ => "https://ignored.example" }));

        contributor.Precedence.ShouldBe(300);
        registry.GetProviders().ShouldBe([IntegrationMockModels.ProviderName]);
        registry.GetModel(IntegrationMockModels.ProviderName, IntegrationMockModels.DefaultModelId).ShouldNotBeNull();
    }

    [Fact]
    public void CreateDiscoveryProviders_ReturnsNone()
    {
        new IntegrationMockModelCatalogContributor().CreateDiscoveryProviders(new ModelDiscoveryContext(
            [],
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            _ => throw new InvalidOperationException("The integration mock has no discovery overlay."),
            NullLoggerFactory.Instance)).ShouldBeEmpty();
    }
}
