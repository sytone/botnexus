using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests.Configuration;

/// <summary>
/// <see cref="ProviderServiceResolver"/> is the gateway's only route to a provider-hosted service
/// (#5286): it asks every registered contributor, names no provider, and returns <c>null</c> when no
/// provider offers the service so consumers fall back to their own default.
/// </summary>
public sealed class ProviderServiceResolverTests
{
    [Fact]
    public void Resolve_WithNoContributors_ReturnsNull()
    {
        new ProviderServiceResolver([], CreateManager(new PlatformConfig()))
            .Resolve(ProviderServiceKinds.WebSearchMcp, "github-copilot")
            .ShouldBeNull();
    }

    [Theory]
    [InlineData("", "github-copilot")]
    [InlineData(ProviderServiceKinds.WebSearchMcp, " ")]
    public void Resolve_BlankArguments_ReturnNullWithoutAskingContributors(string kind, string instance)
    {
        var contributor = new RecordingContributor("https://a.example/svc");

        new ProviderServiceResolver([contributor], CreateManager(new PlatformConfig()))
            .Resolve(kind, instance)
            .ShouldBeNull();

        contributor.Calls.ShouldBe(0);
    }

    [Fact]
    public void Resolve_FirstContributorByTypeNameWins_RegardlessOfRegistrationOrder()
    {
        var resolver = new ProviderServiceResolver(
            [new ZuluContributor(), new DecliningContributor(), new AlphaContributor()],
            CreateManager(new PlatformConfig()));

        resolver.Resolve(ProviderServiceKinds.WebSearchMcp, "any").ShouldNotBeNull().Endpoint.ShouldBe("https://alpha.example");
    }

    [Fact]
    public async Task Resolve_CredentialIsResolvedAtUse_NotWhenTheBindingIsCreated()
    {
        var contributor = new RecordingContributor("https://a.example/svc");
        var binding = new ProviderServiceResolver([contributor], CreateManager(new PlatformConfig()))
            .Resolve(ProviderServiceKinds.WebSearchMcp, "any")
            .ShouldNotBeNull();

        contributor.CredentialCalls.ShouldBe(0);
        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBe("credential");
        contributor.CredentialCalls.ShouldBe(1);
    }

    [Fact]
    public void CopilotContributor_OffersNoBindingForANonCopilotInstance()
    {
        // Web search then falls back to the agent's provider API key (pinned in WebToolsContributorTests).
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["openai"] = new() { Type = "openai", ApiKey = "sk-test", BaseUrl = "https://api.openai.com/v1" }
            }
        };

        new ProviderServiceResolver([new CopilotProviderServiceContributor()], CreateManager(config))
            .Resolve(ProviderServiceKinds.WebSearchMcp, "openai")
            .ShouldBeNull();
    }

    [Fact]
    public void CopilotContributor_OffersNoBindingForAnUnknownServiceKind()
    {
        new ProviderServiceResolver([new CopilotProviderServiceContributor()], CreateManager(new PlatformConfig()))
            .Resolve("some-other-service", "github-copilot")
            .ShouldBeNull();
    }

    private static GatewayAuthManager CreateManager(PlatformConfig config)
        => new(new StaticOptionsMonitor(config), NullLogger<GatewayAuthManager>.Instance, new MockFileSystem());

    private class FixedContributor(string endpoint) : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
            => new(endpoint, _ => Task.FromResult<string?>("credential"));
    }

    private sealed class AlphaContributor() : FixedContributor("https://alpha.example");

    private sealed class ZuluContributor() : FixedContributor("https://zulu.example");

    private sealed class DecliningContributor : IProviderServiceContributor
    {
        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context) => null;
    }

    private sealed class RecordingContributor(string endpoint) : IProviderServiceContributor
    {
        public int Calls { get; private set; }

        public int CredentialCalls { get; private set; }

        public ProviderServiceBinding? Bind(string serviceKind, string providerInstance, ProviderServiceContext context)
        {
            Calls++;
            return new ProviderServiceBinding(endpoint, _ =>
            {
                CredentialCalls++;
                return Task.FromResult<string?>("credential");
            });
        }
    }

    private sealed class StaticOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue => value;

        public PlatformConfig Get(string? name) => value;

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }
}
