using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// #4789: a model is registered with the endpoint of the authority its instance had at startup.
/// After <c>login --host</c> moves the instance to another authority, the live credential belongs to
/// the new host while the registered model still points at the old one. The transports must refuse
/// to send before any request leaves the process rather than carry the new token to the old tenant.
/// </summary>
public sealed class CopilotEndpointAuthorityBindingTests
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");
    private static readonly FakeCopilotTenant Fabrikam = new("fabrikam.ghe.com", "gho_fabrikam", "cop_fabrikam", "https://copilot-api.fabrikam.ghe.com", "fabrikam-user");

    public static TheoryData<string, bool> StaleBindings => new()
    {
        { "fabrikam.ghe.com", false },
        { "fabrikam.ghe.com", true },
        { "github.com", false },
        { "github.com", true },
    };

    [Theory]
    [MemberData(nameof(StaleBindings))]
    public async Task TenantModel_WithLiveCredentialForAnotherAuthority_IsRefusedBeforeSending(string liveHost, bool simple)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Contoso, Fabrikam);
        using var http = new HttpClient(server);
        var models = await DiscoverAsync(http, Contoso, CopilotAuthority.From("contoso.ghe.com"));
        var discoveryRequests = server.Requests.Count;
        var live = CopilotAuthority.From(liveHost);

        foreach (var model in models)
        {
            var provider = CreateProvider(http, model);
            Should.Throw<CopilotEndpointValidationException>(() => Start(provider, model, live, "cop_new", simple))
                .Authority.ShouldBe(live);
        }

        server.Requests.Count.ShouldBe(discoveryRequests);
        server.ShouldNotCrossTenants();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenantModel_WithMatchingLiveAuthority_SendsOnlyToTenant(bool simple)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Contoso, Fabrikam);
        using var http = new HttpClient(server);
        var models = await DiscoverAsync(http, Contoso, CopilotAuthority.From("contoso.ghe.com"));
        var discoveryRequests = server.Requests.Count;

        foreach (var model in models)
            _ = await Start(CreateProvider(http, model), model, CopilotAuthority.From("contoso.ghe.com"), Contoso.CopilotToken, simple)
                .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        var inference = server.Requests.Skip(discoveryRequests).ToList();
        inference.ShouldNotBeEmpty();
        inference.ShouldAllBe(r => r.Uri.Host.EndsWith(".contoso.ghe.com", StringComparison.OrdinalIgnoreCase));
        server.ShouldNotCrossTenants();
    }

    [Fact]
    public async Task GitHubDotComModel_WithGitHubDotComAuthority_IsUnchanged()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub);
        using var http = new HttpClient(server);
        var models = await DiscoverAsync(http, GitHub, CopilotAuthority.GitHub);
        var discoveryRequests = server.Requests.Count;

        foreach (var model in models)
            _ = await Start(CreateProvider(http, model), model, CopilotAuthority.GitHub, GitHub.CopilotToken, simple: true)
                .GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));

        server.Requests.Count.ShouldBeGreaterThan(discoveryRequests);
        server.ShouldNotCrossTenants();
    }

    private static async Task<IReadOnlyList<LlmModel>> DiscoverAsync(HttpClient http, FakeCopilotTenant tenant, CopilotAuthority authority)
    {
        var models = await new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(http),
            _ => Task.FromResult<(string?, string?)>((tenant.CopilotToken, tenant.ApiEndpoint)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            "copilot-enterprise",
            authority.IsGitHubDotCom ? null : authority).DiscoverModelsAsync();
        models.ShouldNotBeNull().ShouldNotBeEmpty();
        // One model per transport keeps the matrix small while covering Messages, Completions and Responses.
        return models.Where(m => m.Api.StartsWith("github-copilot-", StringComparison.Ordinal))
            .GroupBy(m => m.Api).Select(g => g.First()).ToList();
    }

    private static IApiProvider CreateProvider(HttpClient http, LlmModel model) => model.Api switch
    {
        "github-copilot-messages" => new CopilotMessagesProvider(http),
        "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
        _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
    };

    private static LlmStream Start(IApiProvider provider, LlmModel model, CopilotAuthority live, string apiKey, bool simple)
    {
        var context = new Context("tests", [new UserMessage(new UserMessageContent("ping"), 1_700_000_000_000L)]);
        var metadata = new Dictionary<string, object> { [CopilotExecutionAuthority.MetadataKey] = live };
        return simple
            ? provider.StreamSimple(model, context, new SimpleStreamOptions { MaxTokens = 64, ApiKey = apiKey, Metadata = metadata })
            : provider.Stream(model, context, new StreamOptions { MaxTokens = 64, ApiKey = apiKey, Metadata = metadata });
    }
}
