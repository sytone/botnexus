using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Configuration;

public sealed class PlatformConfigProviderConfigurationRevisionSourceTests
{
    [Fact]
    public void Capture_ReloadAfterTheCapture_KeepsInstancesAndDeclaredModelsOnTheCapturedRevision()
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(Revision("old-instance", "old-model"), Revision("new-instance", "new-model"));

        var revision = new PlatformConfigProviderConfigurationRevisionSource(monitor).Capture();

        revision.Instances.ShouldHaveSingleItem().Name.ShouldBe("old-instance");
        revision.ConfiguredModels.GetConfiguredModels("old-instance").Select(m => m.Id).ShouldBe(["old-model"]);
        revision.ConfiguredModels.GetConfiguredModels("new-instance").ShouldBeEmpty();
        _ = monitor.Received(1).CurrentValue;
    }

    [Fact]
    public void Capture_WithoutProviders_ReturnsNoInstancesOrModels()
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(new PlatformConfig());

        var revision = new PlatformConfigProviderConfigurationRevisionSource(monitor).Capture();

        revision.Instances.ShouldBeEmpty();
        revision.ConfiguredModels.GetConfiguredModels("anything").ShouldBeEmpty();
    }

    [Fact]
    public void Capture_Authentication_PairsEachInstanceOfTheTypeWithItsOwnBlock()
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
    public void Capture_Authentication_WithoutAnAuthenticationBlock_NeverProjectsTheKey()
    {
        var source = Source(new() { ["openai"] = new() { Type = "openai", ApiKey = "host-resolved-key" } });

        source.GetAuthenticatedInstances("openai").ShouldHaveSingleItem().Authentication.ShouldBeNull();
        source.GetAuthenticatedInstances("missing").ShouldBeEmpty();
    }

    [Fact]
    public void Capture_Authentication_ReloadAfterTheCapture_PairsTheEndpointWithItsOwnRevisionsCredential()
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

        var instance = new PlatformConfigProviderConfigurationRevisionSource(monitor).Capture().Authentication.GetAuthenticatedInstances("microsoft-foundry").ShouldHaveSingleItem();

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

    private static IProviderInstanceAuthenticationSource Source(Dictionary<string, ProviderConfig> providers)
        => new PlatformConfigProviderConfigurationRevisionSource(Monitor(new PlatformConfig { Providers = providers })).Capture().Authentication;

    private static IOptionsMonitor<PlatformConfig> Monitor(PlatformConfig config)
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(config);
        return monitor;
    }

    private static PlatformConfig Revision(string instance, string model) => new()
    {
        Providers = new()
        {
            [instance] = new()
            {
                Type = "openai-compat",
                BaseUrl = "https://models.example.test/v1",
                Chat = new ProviderChatConfig { Api = "openai-completions", Models = [model] },
            },
        },
    };
}