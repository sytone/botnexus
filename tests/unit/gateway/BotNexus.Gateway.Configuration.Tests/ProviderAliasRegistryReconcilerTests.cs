using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// Provider-key aliases follow live configuration: a reload that reassigns an alias key to another
/// provider removes the alias from the running registry, and a reload that hands it back restores it.
/// </summary>
public sealed class ProviderAliasRegistryReconcilerTests
{
    [Fact]
    public async Task Reload_AddsRemovesAndRestoresTheAliasOnTheSameRegistry()
    {
        var registry = new ModelRegistry();
        registry.Register("canonical", Model("canonical"));
        var monitor = new NotifyingOptionsMonitor(Config(aliasType: "canonical-type"));
        using var reconciler = new ProviderAliasRegistryReconciler(
            monitor,
            new PlatformConfigProviderInstanceSource(monitor),
            new ModelCatalogComposer([new ClaimingContributor()]),
            registry,
            NullLogger<ProviderAliasRegistryReconciler>.Instance);

        await reconciler.StartAsync(CancellationToken.None);
        registry.GetModel("alias", "m").ShouldNotBeNull();

        monitor.Publish(Config(aliasType: "other"));
        registry.ResolveProviderKey("alias").ShouldBe("alias");
        registry.GetModel("alias", "m").ShouldBeNull();

        monitor.Publish(Config(aliasType: "canonical-type"));
        registry.GetModel("alias", "m").ShouldNotBeNull();

        await reconciler.StopAsync(CancellationToken.None);
        monitor.Publish(Config(aliasType: "other"));
        registry.ResolveProviderKey("alias").ShouldBe("canonical");
    }

    [Fact]
    public async Task NestedReloadDuringTheRead_IsNotOverwrittenByTheOlderSnapshot()
    {
        var registry = new ModelRegistry();
        var monitor = new NotifyingOptionsMonitor(Config(aliasType: "canonical-type"));
        using var reconciler = new ProviderAliasRegistryReconciler(
            monitor,
            new PlatformConfigProviderInstanceSource(monitor),
            new ModelCatalogComposer([new ClaimingContributor()]),
            registry,
            NullLogger<ProviderAliasRegistryReconciler>.Instance);
        await reconciler.StartAsync(CancellationToken.None);

        monitor.OnNextRead = () => monitor.Publish(Config(aliasType: "canonical-type"));
        monitor.Publish(Config(aliasType: "other"));

        registry.ResolveProviderKey("alias").ShouldBe("canonical");
    }

    [Fact]
    public async Task ReloadThatWouldHideAKeysOwnModelsBehindAnEmptyTarget_KeepsTheKeysModels()
    {
        // At startup "alias" is its own instance and the only key with models; the canonical key
        // belongs to another provider. Removing that entry makes the claim apply, but the canonical
        // key has no catalogue until restart, so the alias must not redirect lookups to it.
        var registry = new ModelRegistry();
        registry.Register("alias", Model("alias"));
        var monitor = new NotifyingOptionsMonitor(Config(aliasType: "canonical-type", canonicalType: "other"));
        using var reconciler = new ProviderAliasRegistryReconciler(
            monitor,
            new PlatformConfigProviderInstanceSource(monitor),
            new ModelCatalogComposer([new ClaimingContributor(claimWhenCanonicalAbsent: true)]),
            registry,
            NullLogger<ProviderAliasRegistryReconciler>.Instance);
        await reconciler.StartAsync(CancellationToken.None);

        monitor.Publish(new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig> { ["alias"] = new() { Type = "canonical-type" } },
        });

        registry.ResolveProviderKey("alias").ShouldBe("alias");
        registry.GetModel("alias", "m").ShouldNotBeNull();
    }

    [Fact]
    public async Task ReloadWhoseAliasClaimThrows_DropsTheUnverifiableAliasesAndRunsLaterListeners()
    {
        var registry = new ModelRegistry();
        registry.Register("canonical", Model("canonical"));
        var monitor = new NotifyingOptionsMonitor(Config(aliasType: "canonical-type"));
        var contributor = new ClaimingContributor();
        using var reconciler = new ProviderAliasRegistryReconciler(
            monitor,
            new PlatformConfigProviderInstanceSource(monitor),
            new ModelCatalogComposer([contributor]),
            registry,
            NullLogger<ProviderAliasRegistryReconciler>.Instance);
        await reconciler.StartAsync(CancellationToken.None);
        var laterListenerRan = false;
        monitor.OnChange((_, _) => laterListenerRan = true);

        contributor.Fail = true;
        Should.NotThrow(() => monitor.Publish(Config(aliasType: "other")));

        // The reload may have given the alias key to another provider, so it must not keep reaching
        // the previous owner's models.
        laterListenerRan.ShouldBeTrue();
        registry.ResolveProviderKey("alias").ShouldBe("alias");
        registry.GetModel("alias", "m").ShouldBeNull();
        registry.GetModel("canonical", "m").ShouldNotBeNull();
    }

    private static PlatformConfig Config(string aliasType, string canonicalType = "canonical-type") => new()
    {
        Providers = new Dictionary<string, ProviderConfig>
        {
            ["canonical"] = new() { Type = canonicalType },
            ["alias"] = new() { Type = aliasType },
        },
    };

    private static LlmModel Model(string provider) => new(
        Id: "m",
        Name: "m",
        Api: "test-api",
        Provider: provider,
        BaseUrl: "https://example.invalid",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 4096,
        MaxTokens: 1024);

    // Claims "alias" for "canonical" only while both keys are configured with the canonical type, or,
    // when asked, also while "canonical" is not configured at all.
    private sealed class ClaimingContributor(bool claimWhenCanonicalAbsent = false) : IModelCatalogContributor
    {
        public bool Fail { get; set; }

        public int Precedence => 0;

        public void RegisterCatalog(ModelCatalogContext context)
        {
        }

        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];

        public IReadOnlyDictionary<string, string> GetProviderAliases(IReadOnlyList<ConfiguredProviderInstance> configured)
        {
            if (Fail)
                throw new InvalidOperationException("alias claim failed");

            var claims = configured.Count(c => c.Type == "canonical-type") == 2
                || (claimWhenCanonicalAbsent && configured.All(c => c.Name != "canonical"));
            return claims
                ? new Dictionary<string, string> { ["alias"] = "canonical" }
                : new Dictionary<string, string>();
        }
    }

    private sealed class NotifyingOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        private readonly List<Action<PlatformConfig, string?>> _listeners = [];
        private PlatformConfig _value = value;

        public Action? OnNextRead { get; set; }

        public PlatformConfig CurrentValue
        {
            get
            {
                var current = _value;
                var hook = OnNextRead;
                OnNextRead = null;
                hook?.Invoke();
                return current;
            }
        }

        public PlatformConfig Get(string? name) => CurrentValue;

        public void Publish(PlatformConfig config)
        {
            _value = config;
            foreach (var listener in _listeners.ToArray())
                listener(config, null);
        }

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener)
        {
            _listeners.Add(listener);
            return new Subscription(() => _listeners.Remove(listener));
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }
}
