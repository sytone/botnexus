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