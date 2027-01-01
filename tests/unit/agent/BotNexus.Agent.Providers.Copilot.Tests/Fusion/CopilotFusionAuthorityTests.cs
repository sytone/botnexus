using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests.Fusion;

/// <summary>
/// Fusion Standard on GHE.com tenants (#4789): routing and the selected model's inference stay on the
/// instance's own tenant, using only that tenant's credential, and an endpoint outside the
/// registered authority is refused before any request is sent.
/// </summary>
public sealed class CopilotFusionAuthorityTests
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");
    private static readonly CopilotAuthority ContosoAuthority = CopilotAuthority.From("contoso.ghe.com");
    private const string Instance = "copilot-contoso";

    [Fact]
    public async Task ResolveAsync_EnterpriseInstance_RoutesAndRunsOnTenantEndpointOnly()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        using var http = new HttpClient(server);
        var registry = new ModelRegistry();
        var models = await new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(http),
            _ => Task.FromResult<(string?, string?)>((Contoso.CopilotToken, Contoso.ApiEndpoint)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            Instance,
            ContosoAuthority).DiscoverModelsAsync();
        foreach (var model in models.ShouldNotBeNull())
            registry.Register(Instance, model);
        var standard = registry.GetModel(Instance, CopilotFusionProvider.StandardModelId).ShouldNotBeNull();
        var fusion = CreateFusion(http, registry, provider => provider == Instance ? ContosoAuthority : null);

        var resolution = await fusion.ResolveAsync(Request(standard, Contoso.CopilotToken), CancellationToken.None);

        resolution.Model.Id.ShouldBe("gpt-4.1");
        resolution.Model.BaseUrl.ShouldBe(Contoso.ApiEndpoint);
        var auto = server.Requests.Where(r => r.Uri.AbsolutePath == "/auto").ShouldHaveSingleItem();
        auto.Uri.ShouldBe(new Uri(Contoso.ApiEndpoint + "/auto"));
        auto.Bearer.ShouldBe(Contoso.CopilotToken);

        using var run = ProviderInvocationRun.Create();
        var context = new Context("tests", [new UserMessage(new UserMessageContent("ping"), 1_700_000_000_000L)]);
        var generation = new GenerationOptions { MaxTokens = 512, ContextWindow = 2048 };
        var account = new ProviderAccountIdentity(Instance, new object(), "g", resolution.Model.BaseUrl, "synthetic-mode");
        var execution = new ProviderExecutionOptions { AccountIdentity = account, ApiKey = Contoso.CopilotToken };
        using var invocation = new LlmClient(new ApiProviderRegistry(), registry)
            .BindPreparedInvocation(resolution, run, context, generation, execution, (_, _) => ValueTask.CompletedTask);
        var options = new SimpleStreamOptions
        {
            MaxTokens = 512, ContextWindow = 2048, ApiKey = Contoso.CopilotToken, AccountIdentity = account,
            PreparedInvocation = invocation, PreparedRequest = invocation.CreateRequest(context, generation)
        };
        _ = await new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
            .StreamSimple(resolution.Model, context, options)
            .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        server.RequestsFor(Contoso).ShouldContain(r => r.Uri.AbsolutePath == "/chat/completions");
        server.RequestsFor(GitHub).ShouldBeEmpty();
        server.RequestsFor(Acme).ShouldBeEmpty();
        server.ShouldNotCrossTenants();
    }

    [Theory]
    [InlineData("https://copilot-api.acme.ghe.com")]
    [InlineData("https://api.individual.githubcopilot.com")]
    [InlineData("https://api.githubcopilot.com")]
    public async Task ResolveAsync_EnterpriseInstanceWithEndpointOutsideTenant_DeniesWithoutRequests(string baseUrl)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        using var http = new HttpClient(server);
        var standard = StandardFor(baseUrl);
        var fusion = CreateFusion(http, new ModelRegistry(), _ => ContosoAuthority);

        await Should.ThrowAsync<ProviderPreparationException>(
            () => fusion.ResolveAsync(Request(standard, Contoso.CopilotToken), CancellationToken.None));

        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_InvalidBindingOrMissingTenantCredential_DeniesWithoutRequests()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        using var http = new HttpClient(server);
        var standard = StandardFor(Contoso.ApiEndpoint ?? string.Empty);

        await Should.ThrowAsync<ProviderPreparationException>(
            () => CreateFusion(http, new ModelRegistry(), _ => null)
                .ResolveAsync(Request(standard, Contoso.CopilotToken), CancellationToken.None));
        await Should.ThrowAsync<ProviderPreparationException>(
            () => CreateFusion(http, new ModelRegistry(), _ => ContosoAuthority)
                .ResolveAsync(Request(standard, apiKey: null), CancellationToken.None));

        server.Requests.ShouldBeEmpty();
    }

    public static TheoryData<string> ForeignExecutionAuthorities => new() { "acme.ghe.com", "github.com" };

    // Configuration moved the instance to Contoso after the execution token was resolved for
    // another authority; the router must not carry that token to Contoso.
    [Theory]
    [MemberData(nameof(ForeignExecutionAuthorities))]
    public async Task ResolveAsync_ExecutionAuthorityDisagreesWithLiveConfiguration_DeniesWithoutRequests(string tokenHost)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        using var http = new HttpClient(server);
        var standard = StandardFor(Contoso.ApiEndpoint ?? string.Empty);
        var request = Request(standard, "cop_issued_elsewhere") with
        {
            Execution = new ProviderExecutionOptions
            {
                ApiKey = "cop_issued_elsewhere",
                Metadata = new Dictionary<string, object> { [CopilotExecutionAuthority.MetadataKey] = CopilotAuthority.From(tokenHost) }
            }
        };

        await Should.ThrowAsync<ProviderPreparationException>(
            () => CreateFusion(http, new ModelRegistry(), _ => ContosoAuthority).ResolveAsync(request, CancellationToken.None));

        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_ExecutionAuthorityMatchingTheTenant_Routes()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        using var http = new HttpClient(server);
        var standard = StandardFor(Contoso.ApiEndpoint ?? string.Empty);
        var registry = new ModelRegistry();
        registry.Register(Instance, new LlmModel("gpt-4.1", "GPT-4.1", "github-copilot-completions", Instance, Contoso.ApiEndpoint ?? string.Empty,
            false, ["text"], new ModelCost(0, 0, 0, 0), 128_000, 16_384));
        var request = Request(standard, Contoso.CopilotToken) with
        {
            Execution = new ProviderExecutionOptions
            {
                ApiKey = Contoso.CopilotToken,
                Metadata = new Dictionary<string, object> { [CopilotExecutionAuthority.MetadataKey] = ContosoAuthority }
            }
        };

        var resolution = await CreateFusion(http, registry, _ => ContosoAuthority).ResolveAsync(request, CancellationToken.None);

        resolution.Model.BaseUrl.ShouldBe(Contoso.ApiEndpoint);
        server.ShouldNotCrossTenants();
    }

    [Theory]
    [InlineData(CopilotFusionProvider.HighModelId)]
    [InlineData(CopilotFusionProvider.MaxModelId)]
    public async Task ResolveAsync_EnterprisePlannerTier_RefusesBeforeDispatch(string id)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        using var http = new HttpClient(server);
        var model = StandardFor(Contoso.ApiEndpoint ?? string.Empty) with { Id = id };
        var fusion = CreateFusion(http, new ModelRegistry(), _ => ContosoAuthority);
        await Should.ThrowAsync<ProviderPreparationException>(() =>
            fusion.ResolveAsync(Request(model, Contoso.CopilotToken), CancellationToken.None));
        server.Requests.ShouldBeEmpty();
    }

    private static CopilotFusionProvider CreateFusion(HttpClient http, ModelRegistry registry, Func<string, CopilotAuthority?> authority)
        => new(http, registry.GetModel, NullLogger<CopilotFusionProvider>.Instance, authorityLookup: authority);

    private static LlmModel StandardFor(string baseUrl)
    {
        var concrete = new LlmModel("gpt-4.1", "GPT-4.1", "github-copilot-completions", Instance, baseUrl, false,
            ["text"], new ModelCost(0, 0, 0, 0), 128_000, 16_384);
        return CopilotFusionProvider.CreateModel(CopilotFusionProvider.StandardModelId, Instance, baseUrl, [concrete]);
    }

    private static ProviderModelResolutionRequest Request(LlmModel standard, string? apiKey) => new(standard,
        new Context("system", [new UserMessage("route me", 1)]),
        new GenerationOptions { MaxTokens = 1024 },
        new ProviderExecutionOptions { ApiKey = apiKey });
}
