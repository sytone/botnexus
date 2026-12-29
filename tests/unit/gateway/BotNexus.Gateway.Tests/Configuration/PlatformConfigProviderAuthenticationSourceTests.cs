using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Configuration;

public sealed class PlatformConfigProviderAuthenticationSourceTests
{
    [Fact]
    public void GetAuthenticatedInstances_PairsEachInstanceOfTheTypeWithItsOwnBlock()
    {
        var source = Source(new()
        {
            ["first"] = new() { Type = "Microsoft-Foundry", BaseUrl = "https://first", ApiKey = "first-key", Authentication = new() { Type = "api-key" } },
            ["other"] = new() { Type = "openai", ApiKey = "other-key", Authentication = new() { Type = "api-key" } },
            ["second"] = new() { Type = "microsoft-foundry", Authentication = new() { Type = "user-assigned-managed-identity", ClientId = "client" } },
        });

        var instances = source.GetAuthenticatedInstances("microsoft-foundry");

        instances.Select(i => i.Instance.Name).ShouldBe(["first", "second"]);
        instances[0].Instance.BaseUrl.ShouldBe("https://first");
        var first = instances[0].Authentication.ShouldNotBeNull();
        first.Type.ShouldBe("api-key");
        first.ApiKey.ShouldBe("first-key");
        instances[0].ToString().ShouldNotContain("first-key");
        var second = instances[1].Authentication.ShouldNotBeNull();
        second.ClientId.ShouldBe("client");
        second.ApiKey.ShouldBeNull();
    }

    [Fact]
    public void GetAuthenticatedInstances_WithoutAnAuthenticationBlock_NeverProjectsTheKey()
    {
        var source = Source(new() { ["openai"] = new() { Type = "openai", ApiKey = "host-resolved-key" } });

        source.GetAuthenticatedInstances("openai").ShouldHaveSingleItem().Authentication.ShouldBeNull();
        source.GetAuthenticatedInstances("missing").ShouldBeEmpty();
    }

    [Fact]
    public void GetAuthenticatedInstances_ReloadDuringTheRead_PairsTheEndpointWithItsOwnRevisionsCredential()
    {
        static PlatformConfig Revision(string endpoint, string key) => new()
        {
            Providers = new()
            {
                ["foundry"] = new() { Type = "microsoft-foundry", BaseUrl = endpoint, ApiKey = key, Authentication = new() { Type = "api-key" } },
            },
        };

        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(Revision("https://old", "old-key"), Revision("https://new", "new-key"));

        var instance = new PlatformConfigProviderAuthenticationSource(monitor).GetAuthenticatedInstances("microsoft-foundry").ShouldHaveSingleItem();

        instance.Instance.BaseUrl.ShouldBe("https://old");
        instance.Authentication.ShouldNotBeNull().ApiKey.ShouldBe("old-key");
        _ = monitor.Received(1).CurrentValue;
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
