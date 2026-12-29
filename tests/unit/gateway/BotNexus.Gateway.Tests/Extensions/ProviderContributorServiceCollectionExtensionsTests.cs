using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using BotNexus.Agent.Providers.Anthropic;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.Compatibility;
using BotNexus.Agent.Providers.Core.ModelFamilies;
using BotNexus.Agent.Providers.Copilot.AccountUsage;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.Embeddings;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.RateLimits;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.RequestHeaders;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Agent.Providers.GitHubModels;
using BotNexus.Agent.Providers.IntegrationMock;
using BotNexus.Agent.Providers.MicrosoftFoundry;
using BotNexus.Agent.Providers.OpenAI;
using BotNexus.Agent.Providers.OpenAICompat;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using BotNexus.Gateway.Abstractions.Extensions;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
                typeof(MicrosoftFoundryModelCatalogContributor),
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
    public void AddProviderContributors_FindsTheCopilotAuthContributor()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();

        services.GetServices<IProviderAuthContributor>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotProviderAuthContributor)]);
    }

    [Fact]
    public void AddProviderContributors_FindsEveryShippedRuntimeContract()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();

        services.GetServices<IProviderHostClaim>().Select(c => c.GetType()).ShouldBe(
            [typeof(AnthropicHostClaim), typeof(CopilotHostClaim), typeof(GitHubModelsHostClaim), typeof(OpenAIHostClaim)],
            ignoreOrder: true);
        services.GetServices<IRateLimitHeaderDialect>().Select(c => c.GetType())
            .ShouldBe([typeof(AnthropicRateLimitHeaderDialect)]);
        services.GetServices<IProviderTenantBoundary>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotTenantBoundary)]);
        services.GetServices<IProviderRequestHeaderContributor>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotRequestHeaderContributor)]);
        services.GetServices<IProviderModelFamilyHint>().Select(c => c.GetType()).ShouldBe(
            [
                typeof(AnthropicModelFamilyHint),
                typeof(CopilotModelFamilyHint),
                typeof(OpenAIModelFamilyHint),
                typeof(OpenAICompatModelFamilyHint),
            ],
            ignoreOrder: true);
        services.GetServices<IChatCompletionsCompatDefaults>().Select(c => c.GetType())
            .ShouldBe([typeof(HostedVendorCompatDefaults)]);
        services.GetServices<IToolCallIdLengthLimit>().Select(c => c.GetType())
            .ShouldBe([typeof(OpenAIToolCallIdLengthLimit)]);
    }

    [Fact]
    public void ProviderContracts_ReturnsEveryDerivedContractButNotTheMarker()
    {
        ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(MultiContractContributor))
            .ShouldBe([typeof(IProviderHostClaim), typeof(IRateLimitHeaderDialect)], ignoreOrder: true);
    }
    /// <summary>
    /// The CLI's model picker composes catalogues from a container that holds only the discovered
    /// contracts, so a catalogue contributor needing a host port must fail discovery everywhere rather
    /// than activation in the CLI alone.
    /// </summary>
    [Fact]
    public void ProviderContracts_AStatelessContractWithConstructorDependencies_IsRejected()
    {
        Should.Throw<InvalidOperationException>(() => ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(PortedCatalogContributor)))
            .Message.ShouldContain(typeof(PortedCatalogContributor).FullName ?? nameof(PortedCatalogContributor));
        ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(AcmeCatalogContributor)).ShouldBe([typeof(IModelCatalogContributor)]);
        ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(AcmeApiContributor)).ShouldBe([typeof(IApiProviderContributor)]);
    }

    [Fact]
    public void ExtensionProviderContracts_NeverIncludesADeployedOnlyContract()
    {
        ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(DeployedOnlyContributor))
            .ShouldBe([typeof(IProviderHostClaim), typeof(IDeployedOnlyContract)], ignoreOrder: true);
        ProviderContributorServiceCollectionExtensions.ExtensionProviderContracts(typeof(DeployedOnlyContributor))
            .ShouldBe([typeof(IProviderHostClaim)]);
    }

    [Fact]
    public void ExtensionProviderContracts_DeployedOnlyContractWithConstructorDependencies_IsRefusedWithoutFailingTheLoad()
    {
        // Shaped like an extension's IProviderAuthContributor: deployed-only and stateless, but taking a dependency.
        Should.Throw<InvalidOperationException>(() => ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(PortedDeployedOnlyContributor)));

        ProviderContributorServiceCollectionExtensions.ExtensionProviderContracts(typeof(PortedDeployedOnlyContributor)).ShouldBeEmpty();
        ProviderContributorServiceCollectionExtensions.HostOnlyProviderContracts(typeof(PortedDeployedOnlyContributor))
            .ShouldBe([typeof(IStatelessDeployedOnlyContract)]);
    }

    [Fact]
    public void AddProviderContributors_IsIdempotent()
    {
        var services = new ServiceCollection().AddProviderContributors().AddProviderContributors();

        services.Count(d => d.ServiceType == typeof(IModelCatalogContributor)).ShouldBe(6);
        services.Count(d => d.ServiceType == typeof(IProviderServiceContributor)).ShouldBe(1);
        services.Count(d => d.ServiceType == typeof(IProviderAuthContributor)).ShouldBe(1);
    }

    [Fact]
    public void ComposedShippedCatalogues_RegisterEveryProviderInPrecedenceOrder()
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var registry = new ModelRegistry();

        services.GetRequiredService<ModelCatalogComposer>()
            .RegisterCatalogs(new ModelCatalogContext(registry, [], FixedEndpoint.None));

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

        services.GetRequiredService<ModelCatalogComposer>()
            .RegisterCatalogs(new ModelCatalogContext(registry, [], new FixedEndpoint(enterprise)));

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

        services.GetRequiredService<ModelCatalogComposer>()
            .RegisterCatalogs(new ModelCatalogContext(registry, [], FixedEndpoint.None));

        // gpt-4o ships in the Copilot, OpenAI and GitHub Models catalogues; Copilot's precedence wins.
        registry.FindModel("gpt-4o").ShouldNotBeNull().Provider.ShouldBe("github-copilot");
        registry.FindModel("gpt-4o", p => p != "github-copilot").ShouldNotBeNull().Provider.ShouldBe("openai");
    }

    /// <summary>
    /// The provider contracts read the gateway's configuration and credential authorities through
    /// ports; each port is the gateway's single authority, never a second copy.
    /// </summary>
    [Fact]
    public void AddProviderHost_WiresTheProviderPortsToTheGatewayAuthorities()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<PlatformConfig>();
        services.AddSingleton<IFileSystem>(new MockFileSystem());
        services.AddProviderHost();
        using var provider = services.BuildServiceProvider();

        var authManager = provider.GetRequiredService<GatewayAuthManager>();
        provider.GetRequiredService<IProviderEndpointResolver>().ShouldBeSameAs(authManager);
        provider.GetRequiredService<IProviderCredentialSource>().ShouldBeSameAs(authManager);
        provider.GetRequiredService<IProviderInstanceSource>().ShouldBeOfType<PlatformConfigProviderInstanceSource>();
        provider.GetRequiredService<IProviderServiceResolver>().ShouldBeOfType<ProviderServiceResolver>();
        provider.GetRequiredService<ProviderModelCatalogComposition>().ShouldNotBeNull();
    }

    [Fact]
    public void AddProviderContributors_FindsEveryShippedTransportAndEmbeddingContract()
    {
        var services = new ServiceCollection().AddProviderContributors().AddProviderContributors();

        services.Where(d => d.ServiceType == typeof(IApiProviderContributor)).Select(d => d.ImplementationType).ShouldBe(
            [
                typeof(AnthropicApiProviderContributor),
                typeof(CopilotApiProviderContributor),
                typeof(IntegrationMockApiProviderContributor),
                typeof(MicrosoftFoundryApiProviderContributor),
                typeof(OpenAIApiProviderContributor),
                typeof(OpenAICompatApiProviderContributor),
            ],
            ignoreOrder: true);
        services.Where(d => d.ServiceType == typeof(IEmbeddingProviderFactory)).Select(d => d.ImplementationType)
            .ShouldBe([typeof(OpenAICompatEmbeddingProviderFactory)]);
        services.Where(d => d.ServiceType == typeof(IProviderAccountUsageSource)).Select(d => d.ImplementationType)
            .ShouldBe([typeof(CopilotAccountUsageSource)]);
    }

    /// <summary>
    /// Hosts call the composition from more than one root; a module that ran twice would attach the
    /// provider handlers to its HTTP clients twice and register its services twice. Discovering the
    /// contracts alone applies no module, so a host such as the CLI never takes on the pipeline.
    /// </summary>
    [Fact]
    public void AddProviderModules_AppliesEachProviderModuleOnce_AndContractDiscoveryAppliesNone()
    {
        new ServiceCollection().AddProviderContributors()
            .ShouldNotContain(d => d.ServiceType == typeof(IProviderModule) || d.ServiceType == typeof(HttpClient));

        var services = new ServiceCollection()
            .AddProviderContributors().AddProviderModules()
            .AddProviderContributors().AddProviderModules();

        services.Where(d => d.ServiceType == typeof(IProviderModule)).Select(d => d.ImplementationType)
            .ShouldBe([typeof(CopilotProviderModule)]);
        services.Count(d => d.ServiceType == typeof(IProviderAccountUsageSource)).ShouldBe(1);
    }

    [Fact]
    public void AddProviderHost_ComposesEveryContributedTransport()
    {
        using var provider = ProviderHost().BuildServiceProvider();

        var registry = provider.GetRequiredService<ApiProviderRegistry>();

        // Microsoft Foundry contributes a transport per configured instance, and this host configures none.
        registry.GetAll().Select(p => p.Api).ShouldBe(
            [
                "anthropic-messages",
                "github-copilot-completions",
                "github-copilot-fusion",
                "github-copilot-messages",
                "github-copilot-responses",
                "integration-mock",
                "openai-compat",
                "openai-completions",
                "openai-responses",
            ],
            ignoreOrder: true);
    }

    [Fact]
    public void AddProviderHost_TwoContributorsClaimingOneApi_FailsComposition()
    {
        var services = ProviderHost();
        services.AddSingleton<IApiProviderContributor>(new AcmeApiContributor());
        services.AddSingleton<IApiProviderContributor>(new AcmeApiContributor());
        using var provider = services.BuildServiceProvider();

        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<ApiProviderRegistry>())
            .Message.ShouldContain("'acme-chat'");
    }

    [Fact]
    public async Task ProviderCatalogStartupService_ComposesCataloguesBeforeAnyServiceStarts()
    {
        using var provider = ProviderHost().BuildServiceProvider();
        var startup = provider.GetServices<IHostedService>().OfType<ProviderCatalogStartupService>().ShouldHaveSingleItem();
        var models = provider.GetRequiredService<ModelRegistry>();
        models.GetProviders().ShouldBeEmpty();

        await startup.StartingAsync(CancellationToken.None);

        models.GetProviders().ShouldContain("github-copilot");
        models.GetProviders().ShouldContain("anthropic");
    }

    /// <summary>
    /// Transports are built when the registry is first resolved and catalogues when startup composes
    /// them; a reload between the two must not register models for instances no transport serves.
    /// </summary>
    [Fact]
    public async Task ProviderCatalogStartupService_AReloadAfterTheTransportsAreBuilt_ComposesTheTransportsRevision()
    {
        var config = new ReloadingConfig(FoundryRevision("foundry-old"));
        var services = ProviderHost();
        services.AddSingleton<IOptionsMonitor<PlatformConfig>>(config);
        using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<ApiProviderRegistry>().Get(MicrosoftFoundryApiProviderContributor.ProviderApi).ShouldNotBeNull();

        config.CurrentValue = FoundryRevision("foundry-new");
        await provider.GetServices<IHostedService>().OfType<ProviderCatalogStartupService>().ShouldHaveSingleItem().StartingAsync(CancellationToken.None);

        var models = provider.GetRequiredService<ModelRegistry>();
        models.GetModel("foundry-old", "deployment").ShouldNotBeNull().Api.ShouldBe(transport.Api);
        models.GetProviders().ShouldNotContain("foundry-new");
    }

    private static PlatformConfig FoundryRevision(string instance) => new()
    {
        Providers = new()
        {
            [instance] = new()
            {
                Type = MicrosoftFoundryApiProviderContributor.ProviderType,
                BaseUrl = $"https://{instance}.services.ai.azure.com/openai/v1",
                Authentication = new ProviderAuthenticationConfig { Type = "entra-default" },
                Chat = new ProviderChatConfig { Api = MicrosoftFoundryApiProviderContributor.ProviderApi, Models = ["deployment"] },
            },
        },
    };

    private sealed class ReloadingConfig(PlatformConfig initial) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue { get; set; } = initial;
        public PlatformConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }

    private static ServiceCollection ProviderHost()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<PlatformConfig>();
        services.AddSingleton<IFileSystem>(new MockFileSystem());
        services.AddProviderHost();
        services.AddProviderHost();
        return services;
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
    /// <summary>
    /// A provider shipped as an extension is a whole provider: its transports, embeddings factory and
    /// account usage source join the shipped sets, and its module configures its own services.
    /// </summary>
    [Fact]
    public void ExtensionLoadedProviderContracts_JoinTheShippedContracts()
    {
        var services = new ServiceCollection().AddProviderContributors();
        var manifest = new ExtensionManifest { Id = "acme", Name = "acme", Version = "1.0.0", EntryAssembly = "acme.dll" };

        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IApiProviderContributor), typeof(AcmeApiContributor));
        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IEmbeddingProviderFactory), typeof(AcmeEmbeddingFactory));
        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IProviderAccountUsageSource), typeof(AcmeUsageSource));

        services.Where(d => d.ServiceType == typeof(IApiProviderContributor)).Select(d => d.ImplementationType)
            .ShouldContain(typeof(AcmeApiContributor));
        services.Where(d => d.ServiceType == typeof(IApiProviderContributor)).Select(d => d.ImplementationType)
            .ShouldContain(typeof(CopilotApiProviderContributor));
        services.Where(d => d.ServiceType == typeof(IEmbeddingProviderFactory)).Select(d => d.ImplementationType)
            .ShouldBe([typeof(OpenAICompatEmbeddingProviderFactory), typeof(AcmeEmbeddingFactory)], ignoreOrder: true);
        services.Where(d => d.ServiceType == typeof(IProviderAccountUsageSource)).Select(d => d.ImplementationType)
            .ShouldBe([typeof(CopilotAccountUsageSource), typeof(AcmeUsageSource)], ignoreOrder: true);
    }

    [Fact]
    public void TryApplyProviderModule_AModuleWithoutAParameterlessConstructor_FailsInsteadOfBeingSkipped()
    {
        var services = new ServiceCollection();

        Should.Throw<InvalidOperationException>(
                () => ProviderContributorServiceCollectionExtensions.TryApplyProviderModule(services, typeof(PortedModule)))
            .Message.ShouldContain(typeof(PortedModule).FullName ?? nameof(PortedModule));
        services.ShouldBeEmpty();
    }

    [Fact]
    public void TryApplyProviderModule_AppliesAnExtensionModuleOnceAndIgnoresOtherTypes()
    {
        var services = new ServiceCollection();

        ProviderContributorServiceCollectionExtensions.TryApplyProviderModule(services, typeof(AcmeModule)).ShouldBeTrue();
        ProviderContributorServiceCollectionExtensions.TryApplyProviderModule(services, typeof(AcmeModule)).ShouldBeFalse();
        ProviderContributorServiceCollectionExtensions.TryApplyProviderModule(services, typeof(AcmeApiContributor)).ShouldBeFalse();

        services.Count(d => d.ServiceType == typeof(AcmeModuleMarker)).ShouldBe(1);
        services.Where(d => d.ServiceType == typeof(IProviderModule)).Select(d => d.ImplementationType).ShouldBe([typeof(AcmeModule)]);
    }

    [Fact]
    public void ExtensionLoadedContributors_JoinTheShippedContributors()
    {
        var services = new ServiceCollection().AddProviderContributors();
        var manifest = new ExtensionManifest { Id = "acme", Name = "acme", Version = "1.0.0", EntryAssembly = "acme.dll" };

        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IModelCatalogContributor), typeof(AcmeCatalogContributor));
        ChannelExtensionHostedServiceBarrierTests.RegisterExtensionService(services, manifest, typeof(IProviderServiceContributor), typeof(AcmeServiceContributor));

        using var provider = services.BuildServiceProvider();
        var catalogues = provider.GetServices<IModelCatalogContributor>().ToList();
        catalogues.Count.ShouldBe(7);
        catalogues.ShouldContain(c => c is AcmeCatalogContributor);
        catalogues.ShouldContain(c => c is CopilotModelCatalogContributor);
        provider.GetServices<IProviderServiceContributor>().Select(c => c.GetType())
            .ShouldBe([typeof(CopilotProviderServiceContributor), typeof(AcmeServiceContributor)], ignoreOrder: true);
        provider.GetRequiredService<ModelCatalogComposer>().Contributors[^1].ShouldBeOfType<AcmeCatalogContributor>();
    }

    private sealed class MultiContractContributor : IProviderHostClaim, IRateLimitHeaderDialect, IDisposable
    {
        public string ProviderId => "multi";
        public IReadOnlyList<string> Domains => [];
        public int Precedence => 0;
        public RateLimitHeaderNames Names => RateLimitHeaderNames.Conventional;
        public void Dispose() { }
    }

    /// <summary>
    /// A host's own contracts are discovered in the same pass as the provider contracts: host
    /// implementations may take dependencies, while provider contributors stay parameterless: a
    /// stateless contributor with dependencies is rejected rather than silently left unregistered.
    /// </summary>
    [Fact]
    public void AddProviderContributors_WithHostContracts_RegistersBothInOnePass()
    {
        var services = new ServiceCollection().AddProviderContributors(
            typeof(ProviderContributorServiceCollectionExtensionsTests).Assembly, [typeof(IHostProbeContract)]);

        services.ShouldContain(d => d.ServiceType == typeof(IHostProbeContract) && d.ImplementationType == typeof(HostProbeWithDependency));
        services.ShouldContain(d => d.ServiceType == typeof(IModelCatalogContributor) && d.ImplementationType == typeof(ParameterlessProbeCatalog));
        Should.Throw<InvalidOperationException>(() => ProviderContributorServiceCollectionExtensions.ProviderContracts(typeof(DependentProbeCatalog)))
            .Message.ShouldContain(typeof(DependentProbeCatalog).FullName ?? nameof(DependentProbeCatalog), Case.Sensitive);
    }

    /// <summary>A stand-in for a host-owned provider-facing contract.</summary>
    public interface IHostProbeContract;

    /// <summary>A host-contract implementation the container constructs.</summary>
    public sealed class HostProbeWithDependency(IFileSystem fileSystem) : IHostProbeContract
    {
        /// <summary>Keeps the constructor dependency observable.</summary>
        public IFileSystem FileSystem { get; } = fileSystem;
    }

    /// <summary>A discoverable catalogue contributor.</summary>
    public sealed class ParameterlessProbeCatalog : IModelCatalogContributor
    {
        /// <inheritdoc />
        public int Precedence => 2000;
        /// <inheritdoc />
        public void RegisterCatalog(ModelCatalogContext context) { }
        /// <inheritdoc />
        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }

    // Not exported, so the assembly scan above does not reject it; the test checks it directly.
    private sealed class DependentProbeCatalog(IFileSystem fileSystem) : IModelCatalogContributor
    {
        /// <summary>Keeps the constructor dependency observable.</summary>
        public IFileSystem FileSystem { get; } = fileSystem;
        /// <inheritdoc />
        public int Precedence => 2001;
        /// <inheritdoc />
        public void RegisterCatalog(ModelCatalogContext context) { }
        /// <inheritdoc />
        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }

    private sealed class HiddenContributor;

    public interface IDeployedOnlyContract : IDeployedProviderContract;

    public interface IStatelessDeployedOnlyContract : IDeployedProviderContract, IStatelessProviderContract;

    private sealed class PortedDeployedOnlyContributor(FixedEndpoint endpoint) : IStatelessDeployedOnlyContract
    {
        public string? Endpoint => endpoint.GetApiEndpoint("ported");
    }

    private sealed class DeployedOnlyContributor : IProviderHostClaim, IDeployedOnlyContract
    {
        public string ProviderId => "deployed";
        public IReadOnlyList<string> Domains => [];
        public int Precedence => 0;
    }

    private sealed class FixedEndpoint(string? endpoint) : IProviderEndpointResolver
    {
        public static readonly FixedEndpoint None = new(null);

        public string? GetApiEndpoint(string providerInstance) => endpoint;
    }

    private sealed class AcmeCatalogContributor : IModelCatalogContributor
    {
        public int Precedence => 1000;
        public void RegisterCatalog(ModelCatalogContext context) { }
        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }

    private sealed class PortedCatalogContributor(IProviderInstanceSource instances) : IModelCatalogContributor
    {
        public int Precedence => instances.GetHashCode();
        public void RegisterCatalog(ModelCatalogContext context) { }
        public IReadOnlyList<IModelDiscoveryProvider> CreateDiscoveryProviders(ModelDiscoveryContext context) => [];
    }

    private sealed class AcmeApiContributor : IApiProviderContributor
    {
        public IReadOnlyList<IApiProvider> CreateApiProviders()
        {
            var provider = Substitute.For<IApiProvider>();
            provider.Api.Returns("acme-chat");
            return [provider];
        }
    }

    private sealed class AcmeEmbeddingFactory : IEmbeddingProviderFactory
    {
        public string Api => "acme-embeddings";
        public IEmbeddingProvider Create(EmbeddingEndpoint endpoint) => Substitute.For<IEmbeddingProvider>();
    }

    private sealed class AcmeUsageSource : IProviderAccountUsageSource
    {
        public string ProviderType => "acme";
        public string DefaultInstance => "acme";
        public long LegacyUnattributedObservations => 0;
        public IReadOnlyList<AdvertisedUsageInstance> ListInstances() => [];
        public bool Serves(string instance) => false;
        public ProviderAccountQuotaState ReadQuota(string instance) => throw new InvalidOperationException("not served");
        public Task<ProviderAccountQuotaState> RefreshQuotaAsync(string instance, bool force, CancellationToken cancellationToken)
            => throw new InvalidOperationException("not served");
        public ProviderAccountUsage? ReadUsage(string instance, CancellationToken cancellationToken) => null;
    }

    private sealed class AcmeModuleMarker;

    private sealed class AcmeModule : IProviderModule
    {
        public void ConfigureServices(IProviderModuleBuilder builder) => builder.Services.AddSingleton<AcmeModuleMarker>();
    }

    private sealed class PortedModule(AcmeModuleMarker marker) : IProviderModule
    {
        public void ConfigureServices(IProviderModuleBuilder builder) => builder.Services.AddSingleton(marker);
    }

    private sealed class AcmeServiceContributor : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context) => null;
    }
}
