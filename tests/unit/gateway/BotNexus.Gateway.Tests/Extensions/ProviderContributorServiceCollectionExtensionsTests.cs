using System.Reflection;
using BotNexus.Agent.Providers.Anthropic;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.GitHubModels;
using BotNexus.Agent.Providers.IntegrationMock;
using BotNexus.Agent.Providers.OpenAI;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Gateway.Tests.Extensions;

/// <summary>
/// The gateway discovers provider contracts from the provider packages deployed beside it (#5286),
/// so adding a provider package is enough for its catalogue and services to participate.
/// </summary>
public sealed class ProviderContributorServiceCollectionExtensionsTests
{
    [Fact]
    public void AddProviderContributors_FindsEveryShippedCatalogueContributor()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();

        services.GetServices<IModelCatalogContributor>().Select(c => c.GetType()).ShouldBe(
            [
                typeof(AnthropicModelCatalogContributor),
                typeof(CopilotModelCatalogContributor),
                typeof(GitHubModelsModelCatalogContributor),
                typeof(IntegrationMockModelCatalogContributor),
                typeof(OpenAIModelCatalogContributor),
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void AddProviderContributors_FindsTheCopilotServiceContributor()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();

        services.GetServices<IProviderServiceContributor>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotProviderServiceContributor)]);
    }

    [Fact]
    public void AddProviderContributors_IsIdempotent()
    {
        var services = new ServiceCollection().AddProviderContributors().AddProviderContributors();

        services.Count(d => d.ServiceType == typeof(IModelCatalogContributor)).ShouldBe(5);
        services.Count(d => d.ServiceType == typeof(IProviderServiceContributor)).ShouldBe(1);
    }

    [Fact]
    public void ComposedShippedCatalogues_RegisterEveryProviderInPrecedenceOrder()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var registry = new ModelRegistry();

        ModelCatalogComposer.RegisterCatalogs(
            services.GetServices<IModelCatalogContributor>(),
            new ModelCatalogContext(registry, [], _ => null));

        registry.GetProviders().ShouldBe(["github-copilot", "anthropic", "openai", "integration-mock", "github-models"]);
        foreach (var provider in registry.GetProviders())
        {
            registry.GetModels(provider).ShouldAllBe(model =>
                !string.IsNullOrWhiteSpace(model.Id) &&
                !string.IsNullOrWhiteSpace(model.Name) &&
                !string.IsNullOrWhiteSpace(model.Api) &&
                !string.IsNullOrWhiteSpace(model.Provider) &&
                model.ContextWindow > 0 &&
                model.MaxTokens > 0);
        }
    }

    [Fact]
    public void ComposedShippedCatalogues_AnEnterpriseEndpointMovesOnlyCopilot()
    {
        const string enterprise = "https://api.enterprise.githubcopilot.com";
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var registry = new ModelRegistry();

        ModelCatalogComposer.RegisterCatalogs(
            services.GetServices<IModelCatalogContributor>(),
            new ModelCatalogContext(registry, [], _ => enterprise));

        registry.GetModels("github-copilot").ShouldAllBe(m => m.BaseUrl == enterprise);
        registry.GetModels("anthropic").ShouldAllBe(m => m.BaseUrl == "https://api.anthropic.com");
        registry.GetModels("openai").ShouldAllBe(m => m.BaseUrl == "https://api.openai.com/v1");
        registry.GetModels("github-models").ShouldAllBe(m => m.BaseUrl == GitHubModelsProvider.BaseUrl);
    }

    [Fact]
    public void ComposedShippedCatalogues_AnUnqualifiedSharedIdResolvesToCopilot()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var registry = new ModelRegistry();

        ModelCatalogComposer.RegisterCatalogs(
            services.GetServices<IModelCatalogContributor>(),
            new ModelCatalogContext(registry, [], _ => null));

        // gpt-4o ships in the Copilot, OpenAI and GitHub Models catalogues; Copilot's precedence wins.
        registry.FindModel("gpt-4o").ShouldNotBeNull().Provider.ShouldBe("github-copilot");
        registry.FindModel("gpt-4o", p => p != "github-copilot").ShouldNotBeNull().Provider.ShouldBe("openai");
    }

    [Fact]
    public void TryLoad_AProviderAssemblyOutsideTheHostGraph_IsSkippedInsteadOfThrowing()
    {
        ProviderContributorServiceCollectionExtensions
            .TryLoad(new AssemblyName(ProviderContributorServiceCollectionExtensions.ProviderAssemblyPrefix + "DoesNotExist"))
            .ShouldBeNull();
    }

    [Fact]
    public void ExportedTypes_ReturnsOnlyTypesVisibleOutsideTheAssembly()
    {
        var types = ProviderContributorServiceCollectionExtensions.ExportedTypes(typeof(ProviderContributorServiceCollectionExtensionsTests).Assembly).ToList();

        types.ShouldContain(typeof(ProviderContributorServiceCollectionExtensionsTests));
        types.ShouldNotContain(typeof(HiddenContributor));
        types.ShouldAllBe(type => type.IsVisible);
    }

    /// <summary>
    /// An extension-loaded provider contributes through the same contracts: the extension loader
    /// must add its contributors to the set rather than skip them because a shipped one is present.
    /// </summary>
    [Fact]
    public void ExtensionLoadedContributors_JoinTheShippedContributors()
    {
        var services = new ServiceCollection().AddProviderContributors();
        var manifest = new ExtensionManifest { Id = "acme", Name = "acme", Version = "1.0.0", EntryAssembly = "acme.dll" };

        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IModelCatalogContributor), typeof(AcmeCatalogContributor));
        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IProviderServiceContributor), typeof(AcmeServiceContributor));

        using var provider = services.BuildServiceProvider();
        var catalogues = provider.GetServices<IModelCatalogContributor>().ToList();
        catalogues.Count.ShouldBe(6);
        catalogues.ShouldContain(c => c is AcmeCatalogContributor);
        catalogues.ShouldContain(c => c is CopilotModelCatalogContributor);
        provider.GetServices<IProviderServiceContributor>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotProviderServiceContributor), typeof(AcmeServiceContributor)], ignoreOrder: true);
    }

    private sealed class HiddenContributor;

    private sealed class AcmeCatalogContributor : IModelCatalogContributor
    {
        public int Precedence => 1000;
        public void RegisterCatalog(ModelCatalogContext context) { }
        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }

    private sealed class AcmeServiceContributor : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context) => null;
    }
}
