using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Configuration;

public sealed class PlatformConfigProviderAuthenticationSourceTests
{
    [Fact]
    public void GetAuthentication_ProjectsTheBlockWithTheInstanceKey_ExactKeyFirst()
    {
        var source = Source(new()
        {
            ["Foundry"] = new() { ApiKey = "upper-key", Authentication = new() { Type = "api-key" } },
            ["foundry"] = new() { ApiKey = "lower-key", Authentication = new() { Type = "user-assigned-managed-identity", ClientId = "client" } },
        });

        var authentication = source.GetAuthentication("foundry").ShouldNotBeNull();

        authentication.Type.ShouldBe("user-assigned-managed-identity");
        authentication.ClientId.ShouldBe("client");
        authentication.ApiKey.ShouldBe("lower-key");
        authentication.ToString().ShouldNotContain("lower-key");
        source.GetAuthentication("FOUNDRY").ShouldNotBeNull().ApiKey.ShouldBe("upper-key");
    }

    [Fact]
    public void GetAuthentication_WithoutAnAuthenticationBlock_ReturnsNull_SoTheKeyIsNeverProjected()
    {
        var source = Source(new() { ["openai"] = new() { ApiKey = "host-resolved-key" } });

        source.GetAuthentication("openai").ShouldBeNull();
        source.GetAuthentication("missing").ShouldBeNull();
    }

    [Fact]
    public void ConfiguredInstances_NeverCarryCredentials()
    {
        var config = new PlatformConfig
        {
            Providers = new() { ["foundry"] = new() { ApiKey = "instance-secret", Authentication = new() { Type = "api-key" } } },
        };

        var instance = new PlatformConfigProviderInstanceSource(Monitor(config)).GetConfiguredProviderInstances().ShouldHaveSingleItem();

        instance.ToString().ShouldNotContain("instance-secret");
        typeof(ConfiguredProviderInstance).GetProperties().ShouldNotContain(p => p.PropertyType == typeof(ConfiguredProviderAuthentication));
    }

    private static PlatformConfigProviderAuthenticationSource Source(Dictionary<string, ProviderConfig> providers)
        => new(Monitor(new PlatformConfig { Providers = providers }));

    private static IOptionsMonitor<PlatformConfig> Monitor(PlatformConfig config)
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(config);
        return monitor;
    }
}
