using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests.Configuration;

/// <summary>
/// The gateway's provider service resolution over its real configuration and credential ports
/// (#5286): a provider that does not host a service offers no binding, so consumers fall back to
/// their own no-binding behaviour. The resolver's own contract is pinned in the Core tests.
/// </summary>
public sealed class ProviderServiceResolverTests
{
    [Fact]
    public void CopilotContributor_OffersNoBindingForANonCopilotInstance()
    {
        // WebToolsContributorTests pins that web search then sends no credential.
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["openai"] = new() { Type = "openai", ApiKey = "sk-test", BaseUrl = "https://api.openai.com/v1" }
            }
        };

        CreateResolver(config)
            .Resolve(ProviderServiceKinds.WebSearchMcp, "openai")
            .ShouldBeNull();
    }

    [Fact]
    public void CopilotContributor_OffersNoBindingForAnUnknownServiceKind()
    {
        CreateResolver(new PlatformConfig())
            .Resolve("some-other-service", "github-copilot")
            .ShouldBeNull();
    }

    private static ProviderServiceResolver CreateResolver(PlatformConfig config)
    {
        var monitor = new StaticOptionsMonitor(config);
        var manager = new GatewayAuthManager(monitor, NullLogger<GatewayAuthManager>.Instance, new MockFileSystem(), [new CopilotProviderAuthContributor()]);
        return new ProviderServiceResolver(
            [new CopilotProviderServiceContributor()],
            new PlatformConfigProviderInstanceSource(monitor),
            manager,
            manager,
            NullLogger<ProviderServiceResolver>.Instance);
    }

    private sealed class StaticOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue => value;

        public PlatformConfig Get(string? name) => value;

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }
}
