using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Services;
using BotNexus.Gateway.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// #4789: auxiliary model selection (auto-title, compaction summaries) never moves a conversation
/// across a Copilot authority boundary. A GHE.com conversation stays on its own instance, and
/// other conversations never fall onto a tenant instance.
/// </summary>
public sealed class AuxiliaryModelBoundaryTests
{
    private const string Acme = "copilot-acme";
    private const string Contoso = "copilot-contoso";
    private const string SharedModel = "gpt-4.1";
    private const string Public = "openai";

    private static readonly string[] TenantInstances = [Acme, Contoso];

    [Fact]
    public void AutoTitle_TenantOrigin_UsesItsOwnInstanceForSharedModelId()
        => CreateTitleService().ResolveModel(SharedModel, Contoso).Provider.ShouldBe(Contoso);

    [Fact]
    public void AutoTitle_TenantOrigin_FallsBackOnlyWithinItsOwnInstance()
        => CreateTitleService().ResolveModel("unregistered-model", Contoso).Provider.ShouldBe(Contoso);

    [Fact]
    public void AutoTitle_TenantOriginWithoutModels_FailsInsteadOfLeavingTheTenant()
    {
        var boundary = CreateBoundary(("copilot-empty", "empty.ghe.com"));
        var service = new ConversationAutoTitleService(Mock.Of<IConversationStore>(), CreateClient(), NullLogger.Instance, modelBoundary: boundary);

        Should.Throw<InvalidOperationException>(() => service.ResolveModel(SharedModel, "copilot-empty"));
    }

    [Theory]
    [InlineData("openai", SharedModel)]
    [InlineData("openai", "unregistered-model")]
    [InlineData(null, SharedModel)]
    [InlineData(null, "unregistered-model")]
    public void AutoTitle_NonTenantOrigin_NeverLandsOnATenantInstance(string? origin, string preferred)
        => TenantInstances.ShouldNotContain(CreateTitleService().ResolveModel(preferred, origin).Provider);

    [Fact]
    public void AutoTitle_WithoutModelBoundary_KeepsUnqualifiedLookup()
        => new ConversationAutoTitleService(Mock.Of<IConversationStore>(), CreateClient(), NullLogger.Instance)
            .ResolveModel(SharedModel, null).Provider.ShouldBe(Acme);

    [Theory]
    [InlineData(null, null, Contoso)]
    [InlineData(SharedModel, null, Contoso)]
    [InlineData(SharedModel, Acme, Acme)]
    [InlineData(null, Acme, Acme)]
    public void Compaction_TenantBoundary_KeepsEveryCandidateOnThatInstance(string? model, string? summarizationProvider, string origin)
    {
        var candidates = CreateCompactor().BuildCandidateModels(model, summarizationProvider, summarizationProvider ?? origin);

        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(candidate => candidate.Provider == origin);
    }

    [Theory]
    [InlineData(SharedModel, "openai")]
    [InlineData(null, "openai")]
    [InlineData(SharedModel, null)]
    public void Compaction_NonTenantOrigin_NeverFallsBackOntoATenant(string? model, string? origin)
    {
        var candidates = CreateCompactor().BuildCandidateModels(model, null, origin);

        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(candidate => candidate.Provider != Acme && candidate.Provider != Contoso);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Compaction_BlankSummarizationProvider_StaysOnTheAgentsTenant(string? summarizationProvider)
    {
        var (compactor, session) = CreateCompactorForAgent(Contoso, modelOverride: null);

        var origin = compactor.ResolveSummaryOriginProvider(summarizationProvider, session);
        var candidates = compactor.BuildCandidateModels(null, summarizationProvider, origin);

        origin.ShouldBe(Contoso);
        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(candidate => candidate.Provider == Contoso);
    }

    [Fact]
    public void Compaction_PublicAgentOverriddenToTenant_StaysOnTheOverrideTenant()
    {
        var (compactor, session) = CreateCompactorForAgent(Public, modelOverride: $"{Contoso}/{SharedModel}");

        var origin = compactor.ResolveSummaryOriginProvider(null, session);
        var candidates = compactor.BuildCandidateModels(null, null, origin);

        origin.ShouldBe(Contoso);
        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(candidate => candidate.Provider == Contoso);
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("github-copilot")]
    [InlineData("COPILOT")]
    public void AutoTitle_TenantBoundCanonicalAlias_UsesTheCanonicalRegistryKey(string origin)
    {
        var service = new ConversationAutoTitleService(Mock.Of<IConversationStore>(), CreateClient(), NullLogger.Instance,
            modelBoundary: CreateBoundary(("github-copilot", "canon.ghe.com"), (Acme, "acme.ghe.com")));

        service.ResolveModel(SharedModel, origin).Provider.ShouldBe("github-copilot");
        service.ResolveModel("unregistered-model", origin).Provider.ShouldBe("github-copilot");
    }

    [Fact]
    public void Compaction_TenantBoundCanonicalAlias_KeepsCandidatesOnTheCanonicalRegistryKey()
    {
        var compactor = new LlmSessionCompactor(CreateClient(), NullLogger<LlmSessionCompactor>.Instance,
            modelBoundary: CreateBoundary(("github-copilot", "canon.ghe.com"), (Acme, "acme.ghe.com")));

        var candidates = compactor.BuildCandidateModels(null, null, "copilot");

        candidates.ShouldNotBeEmpty();
        candidates.ShouldAllBe(candidate => candidate.Provider == "github-copilot");
    }

    [Theory]
    [InlineData(null, Public)]
    [InlineData("  ", Public)]
    [InlineData(SharedModel, Public)]
    [InlineData(Contoso + "/" + SharedModel, Contoso)]
    [InlineData(" " + Acme + "/" + SharedModel + " ", Acme)]
    public void SessionModelOverride_EffectiveProvider_MatchesForegroundResolution(string? modelOverride, string expected)
    {
        var session = CreateSession(modelOverride);

        SessionModelOverride.EffectiveProvider(session, Public).ShouldBe(expected);
    }

    [Fact]
    public void Boundaries_Disagreeing_OnTheOrigin_AdmitNothing_FailingClosed()
    {
        var allowed = CreateDisagreeingBoundary().AllowedProviders(Disputed);

        allowed(Disputed).ShouldBeFalse();
        allowed(Public).ShouldBeFalse();
    }

    [Fact]
    public void Boundaries_Disagreeing_OnACandidate_ExcludeItFromEveryOrigin()
    {
        var boundary = CreateDisagreeingBoundary();

        boundary.AllowedProviders(Public)(Disputed).ShouldBeFalse();
        boundary.AllowedProviders(null)(Disputed).ShouldBeFalse();
        boundary.AllowedProviders("tenant-a")(Disputed).ShouldBeFalse();
        boundary.IsTenantBound(Disputed).ShouldBeTrue();
    }

    // The origin's own registered model must not bypass an ambiguous tenant decision.
    [Fact]
    public void AutoTitle_DisagreeingBoundariesOnTheOrigin_FailClosedEvenForTheOriginsOwnModel()
    {
        var service = new ConversationAutoTitleService(Mock.Of<IConversationStore>(), CreateDisputedClient(), NullLogger.Instance,
            modelBoundary: CreateDisagreeingBoundary());

        Should.Throw<InvalidOperationException>(() => service.ResolveModel(SharedModel, Disputed));
    }

    [Fact]
    public void Compaction_DisagreeingBoundariesOnTheOrigin_FailClosedEvenForTheOriginsOwnModel()
    {
        var compactor = new LlmSessionCompactor(CreateDisputedClient(), NullLogger<LlmSessionCompactor>.Instance,
            modelBoundary: CreateDisagreeingBoundary());

        Should.Throw<InvalidOperationException>(() => compactor.BuildCandidateModels(SharedModel, null, Disputed));
    }

    [Fact]
    public void Boundaries_Agreeing_CaseInsensitively_BindTheInstanceToThatTenant()
    {
        var boundary = new AuxiliaryModelBoundary(new FixedInstanceSource([]),
            [new FixedTenantBoundary(Disputed, "tenant-a"), new FixedTenantBoundary(Disputed, "TENANT-A")], NullLogger<AuxiliaryModelBoundary>.Instance);

        boundary.AllowedProviders(Disputed)(Disputed).ShouldBeTrue();
        boundary.AllowedProviders(Disputed)(Public).ShouldBeFalse();
    }

    // Credentials for tenant instances imply tenant content, so a caller that can authenticate
    // auxiliary calls must also supply the boundary that keeps them inside their tenant.
    [Fact]
    public void AutoTitle_AuthManagerWithoutBoundary_IsRejected()
        => Should.Throw<ArgumentNullException>(() => new ConversationAutoTitleService(
            Mock.Of<IConversationStore>(), CreateClient(), NullLogger.Instance, authManager: CreateAuthManager()))
            .ParamName.ShouldBe("modelBoundary");

    [Fact]
    public void Compaction_AuthManagerWithoutBoundary_IsRejected()
        => Should.Throw<ArgumentNullException>(() => new LlmSessionCompactor(
            CreateClient(), NullLogger<LlmSessionCompactor>.Instance, authManager: CreateAuthManager()))
            .ParamName.ShouldBe("modelBoundary");

    private static GatewayAuthManager CreateAuthManager()
        => new(Mock.Of<IOptionsMonitor<PlatformConfig>>(monitor => monitor.CurrentValue == new PlatformConfig()), NullLogger<GatewayAuthManager>.Instance, new System.IO.Abstractions.TestingHelpers.MockFileSystem(), []);

    private const string Disputed = "disputed-instance";

    private static AuxiliaryModelBoundary CreateDisagreeingBoundary()
        => new(new FixedInstanceSource([]),
            [new FixedTenantBoundary(Disputed, "tenant-a"), new FixedTenantBoundary(Disputed, "tenant-b"), new FixedTenantBoundary("tenant-a", "tenant-a")], NullLogger<AuxiliaryModelBoundary>.Instance);

    private static LlmClient CreateDisputedClient()
    {
        var models = new ModelRegistry();
        models.Register(Disputed, Model(Disputed, SharedModel));
        models.Register(Public, Model(Public, SharedModel));
        return new LlmClient(new ApiProviderRegistry(), models);
    }

    private sealed class FixedTenantBoundary(string instance, string tenant) : IProviderTenantBoundary
    {
        public string? ResolveTenantInstance(string providerInstance, IReadOnlyList<ConfiguredProviderInstance> configured)
            => string.Equals(providerInstance, instance, StringComparison.OrdinalIgnoreCase) ? tenant : null;
    }

    private static BotNexus.Gateway.Abstractions.Models.GatewaySession CreateSession(string? modelOverride)
    {
        var session = new BotNexus.Gateway.Abstractions.Models.GatewaySession
        {
            SessionId = Domain.Primitives.SessionId.From("aux-boundary-session"),
            AgentId = Domain.Primitives.AgentId.From("aux-boundary-agent")
        };
        if (modelOverride is not null)
            session.Metadata[SessionModelOverride.MetadataKey] = modelOverride;
        return session;
    }

    private static (LlmSessionCompactor Compactor, BotNexus.Gateway.Abstractions.Models.GatewaySession Session) CreateCompactorForAgent(
        string defaultProvider, string? modelOverride)
    {
        var session = CreateSession(modelOverride);
        var registry = new Mock<BotNexus.Gateway.Abstractions.Agents.IAgentRegistry>();
        registry.Setup(r => r.Get(session.AgentId)).Returns(new BotNexus.Gateway.Abstractions.Models.AgentDescriptor
        {
            AgentId = session.AgentId, DisplayName = "Agent", ModelId = SharedModel, ApiProvider = defaultProvider
        });
        var compactor = new LlmSessionCompactor(CreateClient(), NullLogger<LlmSessionCompactor>.Instance,
            modelBoundary: CreateDefaultBoundary(), agentRegistry: registry.Object);
        return (compactor, session);
    }

    private static ConversationAutoTitleService CreateTitleService()
        => new(Mock.Of<IConversationStore>(), CreateClient(), NullLogger.Instance, modelBoundary: CreateDefaultBoundary());

    private static LlmSessionCompactor CreateCompactor()
        => new(CreateClient(), NullLogger<LlmSessionCompactor>.Instance, modelBoundary: CreateDefaultBoundary());

    private static AuxiliaryModelBoundary CreateDefaultBoundary()
        => CreateBoundary((Acme, "acme.ghe.com"), (Contoso, "contoso.ghe.com"), ("github-copilot", null));

    private static AuxiliaryModelBoundary CreateBoundary(params (string Name, string? Host)[] copilotInstances)
    {
        var configured = copilotInstances
            .Select(i => new ConfiguredProviderInstance(i.Name, "github-copilot", true, i.Host, null))
            .Append(new ConfiguredProviderInstance("openai", "openai", true, null, null))
            .ToList();
        return new AuxiliaryModelBoundary(new FixedInstanceSource(configured), [new CopilotTenantBoundary()], NullLogger<AuxiliaryModelBoundary>.Instance);
    }

    // Tenants are registered first so an unfiltered, insertion-ordered lookup would pick them.
    private static LlmClient CreateClient()
    {
        var models = new ModelRegistry();
        models.ReplaceProviderAliases(new CopilotModelCatalogContributor().GetProviderAliases([]));
        foreach (var provider in new[] { Acme, Contoso, "github-copilot", "openai" })
        {
            models.Register(provider, Model(provider, SharedModel));
            models.Register(provider, Model(provider, $"{provider}-only"));
        }
        return new LlmClient(new ApiProviderRegistry(), models);
    }

    private static LlmModel Model(string provider, string id) => new(
        Id: id,
        Name: id,
        Api: "fake-api",
        Provider: provider,
        BaseUrl: $"https://{provider}.example.com",
        Reasoning: false,
        Input: ["text"],
        Cost: new ModelCost(0, 0, 0, 0),
        ContextWindow: 4096,
        MaxTokens: 512);

    private sealed class FixedInstanceSource(IReadOnlyList<ConfiguredProviderInstance> configured) : IProviderInstanceSource
    {
        public IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances() => configured;
    }
}
