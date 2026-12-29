using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// Ambient GitHub tokens are process-wide, so tests that set them run alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AmbientCopilotTokenCollection
{
    /// <summary>The collection name.</summary>
    public const string Name = "Ambient Copilot token environment";
}

/// <summary>
/// #4789: when the host resolves no credential for a GHE.com instance (for example after a host
/// mismatch), the Copilot transports must not substitute an ambient github.com token
/// (<c>COPILOT_GITHUB_TOKEN</c>, <c>GH_TOKEN</c>, <c>GITHUB_TOKEN</c>) and send it to the tenant.
/// </summary>
[Collection(AmbientCopilotTokenCollection.Name)]
public sealed class CopilotAmbientCredentialTests : IDisposable
{
    private const string Ambient = "ambient-public-token";
    private static readonly string[] Variables = ["COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"];
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");
    private readonly Dictionary<string, string?> _saved = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public CopilotAmbientCredentialTests()
    {
        foreach (var variable in Variables)
            Environment.SetEnvironmentVariable(variable, Ambient);
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _saved)
            Environment.SetEnvironmentVariable(variable, value);
    }

    // The canonical github-copilot key is the only one with an ambient chain, and it can be bound to a tenant.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TenantModelsWithoutResolvedCredential_NeverSendAmbientToken(bool simple)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Contoso);
        using var http = new HttpClient(server);
        var models = await DiscoverAsync(http, Contoso, "github-copilot", CopilotAuthority.From("contoso.ghe.com"));
        var discoveryRequests = server.Requests.Count;

        foreach (var model in models)
            await RunAsync(http, model, simple);

        var inference = server.Requests.Skip(discoveryRequests).ToList();
        inference.ShouldAllBe(r => r.Bearer != Ambient);
        server.ShouldNotCrossTenants();
    }

    [Fact]
    public async Task GitHubDotComModelWithoutResolvedCredential_KeepsAmbientFallback()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub);
        using var http = new HttpClient(server);
        var models = await DiscoverAsync(http, GitHub, "github-copilot", CopilotAuthority.GitHub);
        var discoveryRequests = server.Requests.Count;

        foreach (var model in models)
            await RunAsync(http, model, simple: true);

        server.Requests.Skip(discoveryRequests).Select(r => r.Bearer).ShouldAllBe(bearer => bearer == Ambient);
    }

    private static async Task<IReadOnlyList<LlmModel>> DiscoverAsync(HttpClient http, FakeCopilotTenant tenant, string instance, CopilotAuthority authority)
    {
        var models = await new CopilotModelDiscoveryProvider(
            new CopilotDiscoveryClient(http),
            _ => Task.FromResult<(string?, string?)>((tenant.CopilotToken, tenant.ApiEndpoint)),
            NullLogger<CopilotModelDiscoveryProvider>.Instance,
            instance,
            authority.IsGitHubDotCom ? null : authority).DiscoverModelsAsync();
        models.ShouldNotBeNull().ShouldNotBeEmpty();
        return models;
    }

    private static async Task RunAsync(HttpClient http, LlmModel model, bool simple)
    {
        IApiProvider provider = model.Api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        var context = new Context("tests", [new UserMessage(new UserMessageContent("ping"), 1_700_000_000_000L)]);
        try
        {
            var stream = simple
                ? provider.StreamSimple(model, context, new SimpleStreamOptions { MaxTokens = 64 })
                : provider.Stream(model, context, new StreamOptions { MaxTokens = 64 });
            _ = await stream.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (InvalidOperationException)
        {
            // A missing key may surface synchronously or through the stream; either is a denial.
        }
    }
}
