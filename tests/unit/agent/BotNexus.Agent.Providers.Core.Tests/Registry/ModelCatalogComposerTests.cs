using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Core.Tests.Registry;

/// <summary>
/// The explicit rule that replaced registry insertion order (#5286): contributors run in ascending
/// <see cref="IModelCatalogContributor.Precedence"/> (ties by type name) whatever order DI yields, and
/// <see cref="ModelRegistry.FindModel"/> resolves an unqualified id to the first provider in that
/// order.
/// </summary>
public sealed class ModelCatalogComposerTests
{
    [Fact]
    public void Contributors_SortByPrecedenceThenTypeName_AndDropDuplicateRegistrations()
    {
        IModelCatalogContributor[] contributors =
        [
            new LateContributor(),
            new BetaContributor(),
            new EarlyContributor(),
            new AlphaContributor(),
            new EarlyContributor(),
        ];

        new ModelCatalogComposer(contributors).Contributors.Select(c => c.GetType().Name).ShouldBe(
            ["EarlyContributor", "AlphaContributor", "BetaContributor", "LateContributor"]);
    }

    [Fact]
    public void RegisterCatalogs_ShuffledContributors_TheLowestPrecedenceWinsAnUnqualifiedSharedId()
    {
        var registry = new ModelRegistry();

        new ModelCatalogComposer([new LateContributor(), new EarlyContributor(), new BetaContributor()])
            .RegisterCatalogs(new ModelCatalogContext(registry, [], FakeProviderHost.Empty));

        registry.GetProviders().ShouldBe(["early", "beta", "late"]);
        registry.FindModel("shared")!.Provider.ShouldBe("early");
        registry.FindModel("SHARED")!.Provider.ShouldBe("early");
    }

    [Fact]
    public void FindModel_SkipsProvidersTheFilterRejects()
    {
        var registry = new ModelRegistry();
        new ModelCatalogComposer([new EarlyContributor(), new BetaContributor()])
            .RegisterCatalogs(new ModelCatalogContext(registry, [], FakeProviderHost.Empty));

        registry.FindModel("shared", provider => provider != "early")!.Provider.ShouldBe("beta");
        registry.FindModel("shared", _ => false).ShouldBeNull();
        registry.FindModel("missing").ShouldBeNull();
        registry.FindModel("  ").ShouldBeNull();
    }

    [Fact]
    public void CreateDiscoveryProviders_FollowsContributorOrder()
    {
        var context = new ModelDiscoveryContext(
            [],
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            _ => throw new InvalidOperationException("No client is needed."),
            NullLoggerFactory.Instance);

        var providers = new ModelCatalogComposer([new LateContributor(), new EarlyContributor()])
            .CreateDiscoveryProviders(context);

        providers.Select(p => p.ProviderKey).ShouldBe(["early", "late"]);
    }

    private abstract class FakeContributor(string provider, int precedence) : IModelCatalogContributor
    {
        public int Precedence => precedence;

        public void RegisterCatalog(ModelCatalogContext context)
            => context.Registry.Register(provider, Model("shared", provider));

        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
            => [new NamedDiscovery(provider)];
    }

    private sealed class EarlyContributor() : FakeContributor("early", 0);

    private sealed class AlphaContributor() : FakeContributor("alpha", 50);

    private sealed class BetaContributor() : FakeContributor("beta", 50);

    private sealed class LateContributor() : FakeContributor("late", 100);

    private sealed class NamedDiscovery(string name) : IModelDiscoveryProvider
    {
        public string ProviderKey => name;

        public Task<IReadOnlyList<LlmModel>?> DiscoverModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LlmModel>?>(null);
    }

    private static LlmModel Model(string id, string provider) => new(
        Id: id,
        Name: id,
        Api: "test-api",
        Provider: provider,
        BaseUrl: "https://example.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 32000,
        MaxTokens: 4096);
}
