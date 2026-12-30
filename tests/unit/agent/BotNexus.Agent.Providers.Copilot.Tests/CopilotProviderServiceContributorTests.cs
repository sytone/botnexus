using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Providers.Conformance.Tests;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// Pins the Copilot-owned web-search MCP binding: endpoint derivation (#1797) and the rule that a
/// token only travels to an endpoint its issuing authority trusts (#4789).
/// </summary>
public sealed class CopilotProviderServiceContributorTests
{
    private const string Token = "copilot-token";

    [Fact]
    public void Bind_GitHubDotComWithoutOverride_UsesThePublicMcpEndpoint()
    {
        var binding = Bind([], CopilotProviderInstances.Canonical, endpoint: null);

        binding.ShouldNotBeNull().Endpoint.ShouldBe(CopilotProviderServiceContributor.PublicMcpEndpoint);
    }

    [Fact]
    public void Bind_WebSearch_SuppliesTheCopilotMcpHostHeaders()
    {
        var binding = Bind([], CopilotProviderInstances.Canonical, endpoint: null).ShouldNotBeNull();

        binding.Headers.ShouldBe(new Dictionary<string, string>
        {
            ["X-MCP-Toolsets"] = "web_search",
            ["X-MCP-Host"] = "github-coding-agent",
            ["X-Initiator"] = "agent"
        }, ignoreOrder: true);
    }

    [Theory]
    [InlineData("https://copilot-api.acme.example.com", "https://copilot-api.acme.example.com/mcp")]
    [InlineData("https://copilot-api.acme.example.com/mcp/", "https://copilot-api.acme.example.com/mcp")]
    [InlineData("https://proxy.example.com/copilot", "https://proxy.example.com/copilot/mcp")]
    public void Bind_EnterpriseOverride_AppendsMcpOnce(string overrideEndpoint, string expected)
    {
        var binding = Bind([], CopilotProviderInstances.Canonical, overrideEndpoint);

        binding.ShouldNotBeNull().Endpoint.ShouldBe(expected);
    }

    [Fact]
    public async Task Bind_GheDotComTenant_BindsTheTenantEndpointAndReleasesItsToken()
    {
        ConfiguredProviderInstance[] configured = [new("acme", CopilotProviderInstances.Canonical, true, "acme.ghe.com", null)];

        var binding = Bind(configured, "acme", endpoint: null, issuerHost: "acme.ghe.com").ShouldNotBeNull();

        binding.Endpoint.ShouldBe("https://copilot-api.acme.ghe.com/mcp");
        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBe(Token);
    }

    [Fact]
    public async Task Bind_TokenIssuedByAnotherAuthorityAfterBinding_IsRefused()
    {
        ConfiguredProviderInstance[] configured = [new("acme", CopilotProviderInstances.Canonical, true, "acme.ghe.com", null)];

        var binding = Bind(configured, "acme", endpoint: null, issuerHost: "other.ghe.com").ShouldNotBeNull();

        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Bind_GitHubDotComBoundToATenantEndpoint_RefusesTheToken()
    {
        var binding = Bind([], CopilotProviderInstances.Canonical, "https://copilot-api.acme.ghe.com").ShouldNotBeNull();

        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public void Bind_NonCopilotInstanceOrOtherServiceKind_OffersNothing()
    {
        ConfiguredProviderInstance[] configured = [new("my-llm", "openai", true, null, "https://llm.example.com")];
        var contributor = new CopilotProviderServiceContributor();
        var context = Context(configured, endpoint: null, issuerHost: null);

        contributor.Bind(ProviderServiceKinds.WebSearchMcp, "my-llm", context).ShouldBeNull();
        contributor.Bind("some-other-service", CopilotProviderInstances.Canonical, context).ShouldBeNull();
    }

    [Fact]
    public void Bind_CanonicalInstanceWhoseAliasIsConfiguredForAnotherProvider_StaysACopilotInstance()
    {
        ConfiguredProviderInstance[] configured = [new(CopilotProviderInstances.LegacyAlias, "openai", true, null, "https://llm.example.com")];

        CopilotProviderInstances.FindConfiguration(configured, CopilotProviderInstances.Canonical).ShouldBeNull();
        Bind(configured, CopilotProviderInstances.Canonical, endpoint: null)
            .ShouldNotBeNull().Endpoint.ShouldBe(CopilotProviderServiceContributor.PublicMcpEndpoint);
        Bind(configured, CopilotProviderInstances.LegacyAlias, endpoint: null).ShouldBeNull();
    }

    private static ProviderServiceBinding? Bind(
        IReadOnlyList<ConfiguredProviderInstance> configured,
        string instance,
        string? endpoint,
        string? issuerHost = null)
        => new CopilotProviderServiceContributor().Bind(ProviderServiceKinds.WebSearchMcp, instance, Context(configured, endpoint, issuerHost));

    private static ProviderServiceContext Context(IReadOnlyList<ConfiguredProviderInstance> configured, string? endpoint, string? issuerHost)
    {
        var host = new FakeProviderHost
        {
            Instances = configured,
            Endpoint = _ => endpoint,
            Credential = _ => new ProviderCredential(Token, issuerHost is null ? null : new ProviderCredentialIssuer(issuerHost)),
        };
        return new(host, host, host);
    }
}
