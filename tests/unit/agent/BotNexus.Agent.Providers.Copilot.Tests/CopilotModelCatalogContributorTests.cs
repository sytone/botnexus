using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// The Copilot <see cref="IModelCatalogContributor"/> (#5286): which configured instances receive the
/// built-in catalogue, how each is bound to its authority (#4789), and the precedence that makes
/// Copilot win an unqualified id shared with another provider.
/// </summary>
public sealed class CopilotModelCatalogContributorTests
{
    private readonly CopilotModelCatalogContributor _contributor = new();

    [Fact]
    public void Precedence_IsZero_SoCopilotRegistersAheadOfEveryOtherBuiltInCatalogue()
    {
        _contributor.Precedence.ShouldBe(0);
    }

    [Fact]
    public void RegisterCatalog_NothingConfigured_RegistersTheCanonicalInstanceOnly()
    {
        var registry = new ModelRegistry();

        _contributor.RegisterCatalog(new ModelCatalogContext(registry, [], FakeProviderHost.Empty));

        registry.GetProviders().ShouldBe([CopilotProviderInstances.Canonical]);
        registry.GetModels(CopilotProviderInstances.Canonical).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("acme.ghe.com")]
    public void RegisterCatalog_ClaimsTheLegacyCopilotAlias_EvenForADiscoveryOnlyCanonicalInstance(string? host)
    {
        var registry = new ModelRegistry();
        ConfiguredProviderInstance[] configured = [new("github-copilot", "github-copilot", true, host, null)];

        _contributor.RegisterCatalog(new ModelCatalogContext(registry, configured, FakeProviderHost.Empty));

        registry.ResolveProviderKey("COPILOT").ShouldBe(CopilotProviderInstances.Canonical);
    }
    [Fact]
    public void RegisterCatalog_NamedInstances_RegistersEnabledCopilotTypedInstancesInConfigOrder()
    {
        var registry = new ModelRegistry();
        ConfiguredProviderInstance[] configured =
        [
            new("anthropic", "anthropic", true, null, null),
            new("work", "github-copilot", true, null, null),
            new("disabled", "github-copilot", false, null, null),
            new("copilot", "github-copilot", true, null, null),
            new("WORK", "github-copilot", true, null, null),
            new("home", "GitHub-Copilot", true, null, null),
        ];

        _contributor.RegisterCatalog(new ModelCatalogContext(registry, configured, FakeProviderHost.Empty));

        registry.GetProviders().ShouldBe(["github-copilot", "work", "home"]);
    }

    [Fact]
    public void RegisterCatalog_PassesEachInstanceKeyToTheEndpointResolver()
    {
        var registry = new ModelRegistry();
        ConfiguredProviderInstance[] configured = [new("work", "github-copilot", true, null, null)];

        _contributor.RegisterCatalog(new ModelCatalogContext(
            registry,
            configured,
            new FakeProviderHost { Endpoint = key => key == "work" ? "https://api.enterprise.githubcopilot.com" : null }));

        registry.GetModels("work").ShouldAllBe(m => m.BaseUrl == "https://api.enterprise.githubcopilot.com");
        registry.GetModels("github-copilot").ShouldAllBe(m => m.BaseUrl == "https://api.individual.githubcopilot.com");
    }

    [Fact]
    public void RegisterCatalog_GheDotComInstance_GetsNoPublicBuiltIns()
    {
        var registry = new ModelRegistry();
        ConfiguredProviderInstance[] configured = [new("acme", "github-copilot", true, "acme.ghe.com", null)];

        _contributor.RegisterCatalog(new ModelCatalogContext(registry, configured, FakeProviderHost.Empty));

        registry.GetModels("acme").ShouldBeEmpty();
        registry.GetModels("github-copilot").ShouldNotBeEmpty();
    }

    [Fact]
    public void RegisterCatalog_InvalidConfiguredHost_FailsClosedWithNoBuiltIns()
    {
        var registry = new ModelRegistry();
        ConfiguredProviderInstance[] configured = [new("broken", "github-copilot", true, "not a host", null)];

        _contributor.RegisterCatalog(new ModelCatalogContext(registry, configured, FakeProviderHost.Empty));

        registry.GetModels("broken").ShouldBeEmpty();
    }

    [Fact]
    public void CreateDiscoveryProviders_ReturnsOneProviderPerCopilotInstanceIncludingGheDotCom()
    {
        ConfiguredProviderInstance[] configured =
        [
            new("work", "github-copilot", true, null, null),
            new("acme", "github-copilot", true, "acme.ghe.com", null),
            new("openai", "openai", true, null, null),
        ];
        var requestedClients = new List<string>();

        var discoveries = _contributor.CreateDiscoveryProviders(new ModelDiscoveryContext(
            configured,
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            name =>
            {
                requestedClients.Add(name);
                return new HttpClient();
            },
            NullLoggerFactory.Instance));

        discoveries.Count.ShouldBe(3);
        requestedClients.ShouldBe([CopilotHttpClient.Name]);
    }

    [Fact]
    public async Task CreateDiscoveryProviders_WithoutCredential_DiscoversNothingSoBuiltInsSurvive()
    {
        using var http = new HttpClient();
        var discoveries = _contributor.CreateDiscoveryProviders(new ModelDiscoveryContext(
            [],
            FakeProviderHost.Empty,
            FakeProviderHost.Empty,
            _ => http,
            NullLoggerFactory.Instance));

        (await discoveries.Single().DiscoverModelsAsync()).ShouldBeNull();
    }
}
