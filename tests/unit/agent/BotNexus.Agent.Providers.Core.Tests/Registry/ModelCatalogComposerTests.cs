using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Core.Tests.Registry;

/// <summary>
/// The explicit rule that replaced registry insertion order (#5286): contributors run in ascending
/// <see cref="IModelCatalogContributor.Precedence"/> (ties by type name) whatever order DI yields, and
/// <see cref="ModelRegistry.FindModel"/> resolves an unqualified id to the first provider in that
/// order, including providers whose models only arrive through discovery (#5295).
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
    public void ApplyProviderAliases_EarliestContributorWins_AndAReapplyRemovesAnAliasNoLongerClaimed()
    {
        var registry = new ModelRegistry();
        var composer = new ModelCatalogComposer([new LateAliasContributor(), new EarlyAliasContributor()]);

        composer.RegisterCatalogs(new ModelCatalogContext(registry, [new("short", null, true, null, null)], FakeProviderHost.Empty));
        registry.ResolveProviderKey("short").ShouldBe("early");

        composer.ApplyProviderAliases(registry, []);
        registry.ResolveProviderKey("short").ShouldBe("short");

        composer.ApplyProviderAliases(registry, [new("short", null, true, null, null)]);
        registry.ResolveProviderKey("short").ShouldBe("early");
    }

    [Fact]
    public void ApplyProviderAliases_TargetWhoseCatalogueAnotherContributorRegistered_IsNotAliased()
    {
        // "target" was composed for another provider; a reload that hands the key to the claiming
        // provider must not route "short" to the previous owner's models before they are recomposed.
        var registry = new ModelRegistry();
        var composer = new ModelCatalogComposer([new TargetOwnerContributor(), new ShortClaimContributor()]);
        composer.RegisterCatalogs(new ModelCatalogContext(registry, [], FakeProviderHost.Empty));

        composer.ApplyProviderAliases(registry, [new("short", null, true, null, null)]);

        registry.ResolveProviderKey("short").ShouldBe("short");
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
    public void ComposeCatalogs_ReturnsDiscoveryProvidersInContributorOrder()
    {
        var providers = new ModelCatalogComposer([new LateContributor(), new EarlyContributor()])
            .ComposeCatalogs(new ModelCatalogContext(new ModelRegistry(), [], FakeProviderHost.Empty), DiscoveryContext());

        providers.Select(p => p.ProviderKey).ShouldBe(["early", "late"]);
    }

    // #5295: a contributor whose provider has no static catalogue (a GHE.com Copilot tenant) must
    // still rank at its precedence once discovery registers its models, ahead of a later static
    // catalogue that ships the same id. Within the contributor, its static key stays first.
    [Fact]
    public void ComposeCatalogs_DiscoveryOnlyProvider_RanksAtItsContributorsPrecedence()
    {
        var registry = new ModelRegistry();

        new ModelCatalogComposer([new LateContributor(), new TenantContributor()])
            .ComposeCatalogs(new ModelCatalogContext(registry, [], FakeProviderHost.Empty), DiscoveryContext());
        registry.GetProviders().ShouldBe(["tenant-static", "late"]);

        registry.Register("tenant", Model("shared", "tenant"));

        registry.GetProviders().ShouldBe(["tenant-static", "tenant", "late"]);
        registry.FindModel("shared").ShouldNotBeNull().Provider.ShouldBe("tenant");
    }

    [Fact]
    public void ReserveProvider_RanksAKeyBeforeItsModelsArrive_AndIsIdempotent()
    {
        var registry = new ModelRegistry();
        registry.Register("first", Model("shared", "first"));
        registry.ReserveProvider("reserved");
        registry.Register("later", Model("shared", "later"));
        registry.ReserveProvider("later");
        registry.ReserveProvider("RESERVED");

        registry.GetProviders().ShouldBe(["first", "later"]);

        registry.Register("reserved", Model("shared", "reserved"));

        registry.GetProviders().ShouldBe(["first", "reserved", "later"]);
        registry.FindModel("shared", p => p != "first").ShouldNotBeNull().Provider.ShouldBe("reserved");
    }

    [Fact]
    public void OwnedOnlyProviders_RankAfterEveryOrderedProvider()
    {
        var registry = new ModelRegistry();
        registry.ReplaceOwnedRegistrations("config", [new ModelRegistration("owned", Model("shared", "owned"))]);
        registry.Register("base", Model("shared", "base"));

        registry.GetProviders().ShouldBe(["base", "owned"]);
        registry.FindModel("shared").ShouldNotBeNull().Provider.ShouldBe("base");
    }

    [Fact]
    public void Clear_ForgetsReservations()
    {
        var registry = new ModelRegistry();
        registry.ReserveProvider("reserved");
        registry.Register("first", Model("shared", "first"));
        registry.Clear();

        registry.Register("first", Model("shared", "first"));
        registry.Register("reserved", Model("shared", "reserved"));

        registry.GetProviders().ShouldBe(["first", "reserved"]);
    }

    private static ModelDiscoveryContext DiscoveryContext() => new(
        [],
        FakeProviderHost.Empty,
        FakeProviderHost.Empty,
        _ => throw new InvalidOperationException("No client is needed."),
        NullLoggerFactory.Instance);

    private abstract class FakeContributor(string provider, int precedence) : IModelCatalogContributor
    {
        public int Precedence => precedence;

        protected string Provider => provider;

        public void RegisterCatalog(ModelCatalogContext context)
            => context.Registry.Register(provider, Model("shared", provider));

        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
            => [new NamedDiscovery(provider)];
    }

    private sealed class EarlyContributor() : FakeContributor("early", 0);

    private sealed class AlphaContributor() : FakeContributor("alpha", 50);

    private sealed class BetaContributor() : FakeContributor("beta", 50);

    private sealed class LateContributor() : FakeContributor("late", 100);

    private sealed class TenantContributor : IModelCatalogContributor
    {
        public int Precedence => 0;

        public void RegisterCatalog(ModelCatalogContext context)
            => context.Registry.Register("tenant-static", Model("other", "tenant-static"));

        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context)
            => [new NamedDiscovery("tenant-static"), new NamedDiscovery("tenant")];
    }

    private sealed class NamedDiscovery(string name) : IModelDiscoveryProvider
    {
        public string ProviderKey => name;

        public Task<IReadOnlyList<LlmModel>?> DiscoverModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LlmModel>?>(null);
    }

    // Claims "short" for its provider only while an instance named "short" is configured.
    private abstract class AliasContributor(string provider, int precedence) : FakeContributor(provider, precedence), IModelCatalogContributor
    {
        public IReadOnlyDictionary<string, string> GetProviderAliases(IReadOnlyList<ConfiguredProviderInstance> configured)
            => configured.Any(c => c.Name == "short")
                ? new Dictionary<string, string> { ["short"] = Provider }
                : new Dictionary<string, string>();
    }

    private sealed class EarlyAliasContributor() : AliasContributor("early", 0);

    private sealed class TargetOwnerContributor() : FakeContributor("target", 0);

    private sealed class ShortClaimContributor() : FakeContributor("short", 10), IModelCatalogContributor
    {
        public IReadOnlyDictionary<string, string> GetProviderAliases(IReadOnlyList<ConfiguredProviderInstance> configured)
            => configured.Any(c => c.Name == "short")
                ? new Dictionary<string, string> { ["short"] = "target" }
                : new Dictionary<string, string>();
    }

    private sealed class LateAliasContributor() : AliasContributor("late", 100);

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
