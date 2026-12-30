using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;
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

        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var revision = new PlatformConfigProviderConfigurationRevisionSource(snapshots).Capture();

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

        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var revision = new PlatformConfigProviderConfigurationRevisionSource(snapshots).Capture();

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

        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var instance = new PlatformConfigProviderConfigurationRevisionSource(snapshots).Capture().Authentication.GetAuthenticatedInstances("microsoft-foundry").ShouldHaveSingleItem();

        instance.Instance.BaseUrl.ShouldBe("https://old");
        instance.Authentication.ShouldNotBeNull().ApiKey.ShouldBe("old-key");
        _ = monitor.Received(1).CurrentValue;
    }

    [Fact]
    public void Liveness_AReloadThatRewritesIdenticalProviders_StaysCurrent()
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        monitor.Reload(Copilot(host: null, apiKey: null));

        revision.Liveness.IsCurrent("copilot").ShouldBeTrue();
    }

    [Theory]
    [InlineData("acme.ghe.com", null)]
    [InlineData(null, "another-key")]
    public void Liveness_AReloadThatChangesAnyProviderValue_IsNoLongerCurrent(string? host, string? apiKey)
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        monitor.Reload(Copilot(host, apiKey));

        revision.Liveness.IsCurrent("copilot").ShouldBeFalse();
        source.Capture().Liveness.IsCurrent("copilot").ShouldBeTrue();
    }

    [Fact]
    public void Liveness_AReloadThatALaterReloadReverts_StaysStale()
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        monitor.Reload(Copilot("acme.ghe.com", apiKey: null));
        monitor.Reload(Copilot(host: null, apiKey: null));

        revision.Liveness.IsCurrent("copilot").ShouldBeFalse();
    }

    [Fact]
    public void Liveness_AMonitorWithoutChangeCallbacks_StillSeesTheChange()
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(Copilot(host: null, apiKey: null), Copilot("acme.ghe.com", apiKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);

        source.Capture().Liveness.IsCurrent("copilot").ShouldBeFalse();
    }

    [Fact]
    public void Liveness_AnEditToAnotherInstance_LeavesThisInstanceCurrent()
    {
        var monitor = new ReloadingMonitor(TwoInstances(acmeHost: "acme.ghe.com", otherKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        monitor.Reload(TwoInstances(acmeHost: "acme.ghe.com", otherKey: "rotated"));

        revision.Liveness.IsCurrent("copilot-acme").ShouldBeTrue();
        revision.Liveness.IsCurrent("COPILOT-ACME").ShouldBeTrue();
        revision.Liveness.IsCurrent("openai").ShouldBeFalse();
    }

    [Fact]
    public void Liveness_AnInstanceTheRevisionDoesNotDeclare_StaysCurrentUntilItIsDeclared()
    {
        var monitor = new ReloadingMonitor(TwoInstances(acmeHost: "acme.ghe.com", otherKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        monitor.Reload(TwoInstances(acmeHost: "acme.ghe.com", otherKey: "rotated"));
        revision.Liveness.IsCurrent("copilot").ShouldBeTrue("an edit to another instance leaves an undeclared key undeclared");

        var declared = TwoInstances(acmeHost: "acme.ghe.com", otherKey: "rotated");
        declared.Providers!["copilot"] = new() { Type = "github-copilot", Host = "acme.ghe.com" };
        monitor.Reload(declared);
        revision.Liveness.IsCurrent("copilot").ShouldBeFalse();
    }

    [Fact]
    public void Liveness_AddingAnInstanceLeavesTheDeclaredOnesCurrent()
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);
        var revision = source.Capture();

        var grown = Copilot(host: null, apiKey: null);
        grown.Providers!["openai"] = new() { Type = "openai" };
        monitor.Reload(grown);

        revision.Liveness.IsCurrent("copilot").ShouldBeTrue();
        revision.Liveness.IsCurrent("openai").ShouldBeFalse();
    }

    [Fact]
    public void Capture_AReloadObservedWhileItReads_IsNeverOverwrittenByTheOlderValue()
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        monitor.InterleaveNextRead(() => monitor.Reload(Copilot("acme.ghe.com", apiKey: null)));
        using var snapshots = new PlatformConfigSnapshotSource(monitor);
        var source = new PlatformConfigProviderConfigurationRevisionSource(snapshots);

        var revision = source.Capture();
        monitor.Reload(Copilot(host: null, apiKey: null));

        revision.Instances.ShouldHaveSingleItem().Host.ShouldBe("acme.ghe.com");
        revision.Liveness.IsCurrent("copilot").ShouldBeFalse();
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

    [Fact]
    public void AddProviderHost_TheRevisionSourceAndADirectConsumerShareOneSnapshotSource()
    {
        var monitor = new ReloadingMonitor(Copilot(host: null, apiKey: null));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptionsMonitor<PlatformConfig>>(monitor);
        services.AddSingleton<IFileSystem>(new MockFileSystem());
        services.AddProviderHost();
        using var provider = services.BuildServiceProvider();

        var port = provider.GetRequiredService<IPlatformConfigSnapshotSource>();
        port.ShouldBeSameAs(provider.GetRequiredService<PlatformConfigSnapshotSource>());
        var snapshot = port.Current;
        var revision = provider.GetRequiredService<IProviderConfigurationRevisionSource>().Capture();
        revision.Liveness.IsCurrent("copilot").ShouldBeTrue();
        port.IsCurrent(snapshot).ShouldBeTrue("the revision source took its snapshot from the same source and generation");

        monitor.Reload(Copilot("acme.ghe.com", apiKey: null));

        port.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("copilot")).ShouldBeFalse();
        revision.Liveness.IsCurrent("copilot").ShouldBeFalse();
    }

    private static IProviderInstanceAuthenticationSource Source(Dictionary<string, ProviderConfig> providers)
        => new PlatformConfigProviderConfigurationRevisionSource(new PlatformConfigSnapshotSource(Monitor(new PlatformConfig { Providers = providers }))).Capture().Authentication;

    private static PlatformConfig Copilot(string? host, string? apiKey) => new()
    {
        Providers = new() { ["copilot"] = new() { Type = "github-copilot", Host = host, ApiKey = apiKey } },
    };

    private static PlatformConfig TwoInstances(string? acmeHost, string? otherKey) => new()
    {
        Providers = new()
        {
            ["copilot-acme"] = new() { Type = "github-copilot", Host = acmeHost },
            ["openai"] = new() { Type = "openai", ApiKey = otherKey },
        },
    };

    private sealed class ReloadingMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        private Action<PlatformConfig, string?>? _listener;
        private PlatformConfig _current = value;
        private Action? _interleave;

        // Returns the value read, then runs any interleaved reload, as a reload landing just after a
        // reader took the value would.
        public PlatformConfig CurrentValue
        {
            get
            {
                var read = _current;
                var interleave = _interleave;
                _interleave = null;
                interleave?.Invoke();
                return read;
            }
        }

        public PlatformConfig Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener)
        {
            _listener += listener;
            return null;
        }

        public void InterleaveNextRead(Action reload) => _interleave = reload;

        public void Reload(PlatformConfig config)
        {
            _current = config;
            _listener?.Invoke(config, null);
        }
    }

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