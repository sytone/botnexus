using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Fusion;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests.Discovery;

public sealed class CopilotDiscoveryAuthorityTests
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");
    private static readonly CopilotAuthority AcmeAuthority = CopilotAuthority.From("acme.ghe.com");
    private static readonly CopilotAuthority ContosoAuthority = CopilotAuthority.From("contoso.ghe.com");

    [Fact]
    public async Task GetUserAndQuota_EnterpriseAuthority_ReadOnlyFromTenantApiHost()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        var client = new CopilotDiscoveryClient(new HttpClient(server));

        var user = await client.GetUserAsync(Acme.GitHubToken, AcmeAuthority);
        var quota = await client.GetAccountQuotaAsync(Acme.GitHubToken, AcmeAuthority, DateTimeOffset.UnixEpoch);

        user.Login.ShouldBe("acme-user");
        quota.ShouldNotBeEmpty();
        server.Requests.Select(r => r.Uri.AbsoluteUri).ShouldBe([
            "https://api.acme.ghe.com/copilot_internal/user",
            "https://api.acme.ghe.com/copilot_internal/user"]);
        server.ShouldNotCrossTenants();
    }

    [Theory]
    [InlineData("https://eu.copilot-api.contoso.ghe.com")]
    [InlineData("https://api.individual.githubcopilot.com")]
    [InlineData("http://copilot-api.acme.ghe.com")]
    [InlineData("https://copilot-api.acme.ghe.com.evil.net")]
    public async Task GetMetadataAsync_EnterpriseAuthorityForeignEndpoint_RejectsBeforeSending(string endpoint)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        var client = new CopilotDiscoveryClient(new HttpClient(server));

        await Should.ThrowAsync<ArgumentException>(() => client.GetMetadataAsync(endpoint, Acme.CopilotToken, AcmeAuthority));

        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task DiscoverModelsAsync_EnterpriseAuthority_StampsTenantEndpointIncludingFusionStandard()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { StandardTierEnabled = true };
        var provider = new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(new HttpClient(server)),
            _ => Task.FromResult<(string?, string?)>((Contoso.CopilotToken, Contoso.ApiEndpoint)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            "copilot-contoso",
            ContosoAuthority);

        var models = await provider.DiscoverModelsAsync();

        models.ShouldNotBeNull();
        models.Select(m => m.Id).ShouldBe(["claude-sonnet-4.5", "gpt-5.4", "gpt-4.1", CopilotFusionProvider.StandardModelId]);
        models.ShouldAllBe(m => m.BaseUrl == "https://eu.copilot-api.contoso.ghe.com" && m.Provider == "copilot-contoso");
        server.ShouldNotCrossTenants();
    }

    [Theory]
    [InlineData("https://api.individual.githubcopilot.com")]
    [InlineData("https://copilot-api.acme.ghe.com")]
    public async Task DiscoverModelsAsync_EnterpriseAuthorityUntrustedEndpoint_FailsWithoutPublicFallback(string endpoint)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        var provider = new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(new HttpClient(server)),
            _ => Task.FromResult<(string?, string?)>((Contoso.CopilotToken, endpoint)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            "copilot-contoso",
            ContosoAuthority);

        var ex = await Should.ThrowAsync<CopilotEndpointValidationException>(() => provider.DiscoverModelsAsync());

        ex.Message.ShouldNotContain(endpoint);
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task DiscoverModelsAsync_EnterpriseTokenWithoutEndpoint_ReportsEndpointValidationFailure()
    {
        using var server = new FakeCopilotAuthorityServer(Acme);
        var provider = new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(new HttpClient(server)),
            _ => Task.FromResult<(string?, string?)>((Acme.CopilotToken, null)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            "copilot-acme",
            AcmeAuthority);

        await Should.ThrowAsync<CopilotEndpointValidationException>(() => provider.DiscoverModelsAsync());
        server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void MapToLlmModel_EnterpriseAuthorityUntrustedBaseUrl_ThrowsInsteadOfPublicFallback()
    {
        var info = new CopilotModelInfo { Id = "gpt-4.1", SupportedEndpoints = ["/chat/completions"] };

        Should.Throw<CopilotEndpointValidationException>(
            () => CopilotModelDiscoveryProvider.MapToLlmModel(info, "https://api.individual.githubcopilot.com", "copilot-acme", AcmeAuthority));
        CopilotModelDiscoveryProvider.MapToLlmModel(info, "https://evil.example", "github-copilot")
            .ShouldNotBeNull().BaseUrl.ShouldBe("https://api.individual.githubcopilot.com");
    }

    [Fact]
    public async Task FullChain_TwoTenantsAndGitHub_EveryRequestStaysInsideItsAuthority()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        using var http = new HttpClient(server);
        var registry = new ModelRegistry();
        var apiProviders = new ApiProviderRegistry();
        apiProviders.Register(new CopilotMessagesProvider(http));
        apiProviders.Register(new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance));
        apiProviders.Register(new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance));
        var llm = new LlmClient(apiProviders, registry);

        foreach (var (tenant, instance, authority) in new[]
        {
            (GitHub, "github-copilot", CopilotAuthority.GitHub),
            (Acme, "copilot-acme", AcmeAuthority),
            (Contoso, "copilot-contoso", ContosoAuthority),
        })
        {
            var login = await CopilotOAuth.LoginAsync(
                http, authority, overrideBaseUrl: null, (_, _) => Task.CompletedTask,
                (_, _) => Task.CompletedTask, onProgress: null, CancellationToken.None);
            var session = await CopilotOAuth.RefreshAsync(http, login, CancellationToken.None);
            var discovery = new CopilotDiscoveryClient(http);
            (await discovery.GetUserAsync(login.AccessToken, authority)).Login.ShouldBe(tenant.Login);
            (await discovery.GetAccountQuotaAsync(login.AccessToken, authority, DateTimeOffset.UnixEpoch)).ShouldNotBeEmpty();
            var models = await new CopilotModelDiscoveryProvider(
                discovery,
                _ => Task.FromResult<(string?, string?)>((session.AccessToken, session.ApiEndpoint)),
                NullLogger<CopilotModelDiscoveryProvider>.Instance,
                instance,
                authority.IsGitHubDotCom ? null : authority).DiscoverModelsAsync();
            models.ShouldNotBeNull();

            foreach (var model in models)
            {
                registry.Register(instance, model);
                var context = new Context("tests", [new UserMessage(new UserMessageContent("ping"), 1_700_000_000_000L)]);
                var stream = llm.Stream(model, context, new StreamOptions { ApiKey = session.AccessToken });
                _ = await stream.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }

            server.RequestsFor(tenant).Select(r => r.Uri.AbsolutePath).ShouldContain("/v1/messages");
            server.RequestsFor(tenant).Select(r => r.Uri.AbsolutePath).ShouldContain("/responses");
            server.RequestsFor(tenant).Select(r => r.Uri.AbsolutePath).ShouldContain("/chat/completions");
        }

        server.Requests.ShouldNotContain(r => r.Uri.Host == "api.github.com" && r.Bearer != GitHub.GitHubToken);
        server.ShouldNotCrossTenants();
    }
}
