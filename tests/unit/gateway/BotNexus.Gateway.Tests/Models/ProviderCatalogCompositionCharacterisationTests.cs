using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Providers;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Models;
using Microsoft.Extensions.DependencyInjection;
using BotNexus.Agent.Providers.Core.ProviderServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests.Models;

/// <summary>
/// #5286: characterises the complete model registry the gateway composes at startup, so moving
/// each provider's catalogue behind a provider contract can be proven to change nothing. Each
/// snapshot records every registered model's identity, route, headers, compatibility flags,
/// limits and capability flags in registry order, plus the provider an unqualified model id
/// resolves to (registry order decides that, so it is part of the contract).
/// </summary>
public sealed class ProviderCatalogCompositionCharacterisationTests
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");

    [Fact]
    public async Task DefaultConfiguration_RegistrySnapshotIsUnchanged()
    {
        var snapshot = await SnapshotAsync(new PlatformConfig(), authEntries: []);

        AssertMatchesGolden("default", snapshot);
    }

    [Fact]
    public async Task NamedCopilotInstancesWithEnterpriseEndpointOverride_RegistrySnapshotIsUnchanged()
    {
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["github-copilot"] = new() { Type = "github-copilot" },
                ["copilot-work"] = new() { Type = "github-copilot" },
                ["copilot-enterprise"] = new() { Type = "github-copilot", BaseUrl = "https://api.enterprise.githubcopilot.com" },
                ["copilot-disabled"] = new() { Type = "github-copilot", Enabled = false },
                ["openai"] = new() { Type = "openai" },
            }
        };

        var snapshot = await SnapshotAsync(config, authEntries: []);

        AssertMatchesGolden("named-instances", snapshot);
    }

    [Fact]
    public async Task GheDotComInstance_GetsDiscoveryOnlyAndFusionStandard_RegistrySnapshotIsUnchanged()
    {
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["github-copilot"] = new() { Type = "github-copilot" },
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host },
            }
        };

        var snapshot = await SnapshotAsync(
            config,
            authEntries: [("copilot-acme", Entry(Acme, Acme.Host))],
            standardTierEnabled: true);

        snapshot.ShouldContain("copilot-acme|");
        AssertMatchesGolden("ghe-instance", snapshot);
    }

    // #5295: a GHE.com tenant registers no static catalogue, so its models exist only once
    // discovery runs. An id it advertises that a later static catalogue also ships (gpt-4.1, an
    // OpenAI built-in) must still resolve to the tenant, because Copilot's precedence outranks
    // OpenAI's; it must not fall through to OpenAI because discovery happened to run last. The
    // filter models a caller that may not use the github.com instance, which also ships the id.
    [Fact]
    public async Task GheDotComTenant_SharedUnqualifiedId_ResolvesAtCopilotPrecedence()
    {
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["github-copilot"] = new() { Type = "github-copilot" },
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);

        var models = await ComposeAsync(config, CreateManager(config, [("copilot-acme", Entry(Acme, Acme.Host))]), http);

        server.ShouldNotCrossTenants();
        models.GetModel("openai", "gpt-4.1").ShouldNotBeNull("the shared id must exist in a later static catalogue");
        var resolved = models.FindModel("gpt-4.1", provider => provider != "github-copilot");
        resolved.ShouldNotBeNull();
        resolved.Provider.ShouldBe("copilot-acme");
        models.GetProviders().TakeWhile(p => p != "anthropic").ShouldContain("copilot-acme");
    }

    // The endpoint and credential authorities read live configuration. An instance moved from
    // github.com to a GHE.com tenant after the startup revision was captured must never get the
    // tenant's endpoint or token on the revision's public catalogue, so revisions never mix; it is
    // recomposed from the latest revision instead, so the move takes effect without a restart.
    [Fact]
    public async Task InstanceMovedToATenantAfterTheRevision_IsRecomposedOnTheTenantWithoutThePublicCatalogue()
    {
        var revision = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new() { Type = "github-copilot" },
            }
        };
        var live = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new() { Type = "github-copilot", Host = Acme.Host },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, revision, CreateManager(live, [("copilot-work", Entry(Acme, Acme.Host))]), http, live);

        server.ShouldNotCrossTenants();
        var registered = models.GetModels("copilot-work");
        registered.ShouldNotBeEmpty("discovery runs on the latest revision's tenant");
        registered.ShouldAllBe(m => m.BaseUrl.Contains(Acme.Host, StringComparison.OrdinalIgnoreCase));
    }

    // Liveness is per instance: rotating another provider's credential while the catalogue is
    // composed must not withhold an enterprise tenant's endpoint and token, which would leave the
    // tenant with no models until restart.
    [Fact]
    public async Task AnotherInstanceEditedAfterTheRevision_LeavesTheTenantsDiscoveryIntact()
    {
        var revision = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host },
                ["openai"] = new() { Type = "openai" },
            }
        };
        var live = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host },
                ["openai"] = new() { Type = "openai", Enabled = false },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, revision, CreateManager(live, [("copilot-acme", Entry(Acme, Acme.Host))]), http, live);

        server.ShouldNotCrossTenants();
        var registered = models.GetModels("copilot-acme");
        registered.ShouldNotBeEmpty();
        registered.ShouldAllBe(m => m.BaseUrl.Contains(Acme.Host, StringComparison.OrdinalIgnoreCase));
    }

    // A reload on every composition pass leaves the changed instance refused twice; it is skipped,
    // left without models and named in a warning rather than silently left on a stale catalogue.
    [Fact]
    public async Task InstanceStillChangingOnTheRecomposition_IsSkippedWithoutModelsAndAWarningNamingIt()
    {
        var revision = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new() { Type = "github-copilot" },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var manager = CreateManager(revision, authEntries: []);
        var models = new ModelRegistry();
        var monitor = new ReloadingOptionsMonitor(revision);
        var edits = 0;
        // Rotating a key the transports never pin keeps the instance eligible for recomposition.
        var churning = new ChurningEndpoints(manager, () => monitor.Reload(new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new() { Type = "github-copilot", ApiKey = $"key-{++edits}" },
            }
        }));

        await ComposeLiveAsync(models, monitor, churning, manager, http, logger);

        edits.ShouldBeGreaterThanOrEqualTo(2);
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("copilot-work", Case.Sensitive);
        models.GetModels("copilot-work").ShouldBeEmpty();
    }

    // Transports are built once from the startup revision. An instance whose type changed (here
    // from Copilot to Foundry) would get a catalogue no transport serves, so it waits for a restart.
    [Fact]
    public async Task InstanceWhoseTransportInputsChanged_IsLeftWithoutModelsUntilRestart()
    {
        var revision = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new() { Type = "github-copilot" },
            }
        };
        var live = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-work"] = new()
                {
                    Type = "microsoft-foundry",
                    BaseUrl = FoundryEndpoint,
                    Authentication = new ProviderAuthenticationConfig { Type = "entra-default" },
                    Chat = new ProviderChatConfig { Api = FoundryApi, Models = ["gpt-4o"] },
                },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, revision, CreateManager(live, authEntries: []), http, live, logger);

        models.GetModels("copilot-work").ShouldBeEmpty();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("copilot-work", Case.Sensitive);
    }

    // A declaration that appears only in the latest revision has no transport built for it, so the
    // name it takes over (here the implicit canonical instance) is not given the startup revision's
    // public catalogue at the new tenant's endpoint; it waits for a restart.
    [Fact]
    public async Task InstanceNewlyDeclaredAfterTheRevision_IsLeftWithoutModelsUntilRestart()
    {
        var live = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["github-copilot"] = new() { Type = "github-copilot", Host = Acme.Host },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, new PlatformConfig(), CreateManager(live, [("github-copilot", Entry(Acme, Acme.Host))]), http, live, logger);

        server.ShouldNotCrossTenants();
        models.GetModels("github-copilot").ShouldBeEmpty();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("github-copilot", Case.Sensitive);
    }

    // The canonical instance resolves through the legacy alias declaration. Moving that declaration
    // to a tenant recomposes the canonical instance from the latest revision, on the tenant.
    [Fact]
    public async Task AliasDeclarationMovedToATenant_RecomposesTheInstanceItBacksOnTheTenant()
    {
        static PlatformConfig Copilot(string? host) => new()
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot"] = new() { Type = "github-copilot", Host = host },
            }
        };
        var live = Copilot(Acme.Host);
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, Copilot(host: null), CreateManager(live, [("copilot", Entry(Acme, Acme.Host))]), http, live, logger);

        server.ShouldNotCrossTenants();
        var registered = models.GetModels("github-copilot");
        registered.ShouldNotBeEmpty("discovery runs on the latest revision's tenant");
        registered.ShouldAllBe(m => m.BaseUrl.Contains(Acme.Host, StringComparison.OrdinalIgnoreCase));
        logger.Warnings.ShouldBeEmpty();
    }

    // A reload after the instance's last lookup, while its discovery request is in flight, still
    // invalidates what discovery returned: tenant metadata from the old declaration is discarded.
    [Fact]
    public async Task ReloadDuringTheDiscoveryRequest_DiscardsWhatThatDiscoveryRegistered()
    {
        static PlatformConfig AcmeConfig(string? baseUrl) => new()
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host, BaseUrl = baseUrl },
            }
        };
        var startup = AcmeConfig(baseUrl: null);
        var monitor = new ReloadingOptionsMonitor(startup);
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(new ReloadOnFirstRequest(
            server,
            request => request.RequestUri is { AbsolutePath: "/meta" } uri && string.Equals(uri.Host, Acme.ModelHost, StringComparison.OrdinalIgnoreCase),
            () => monitor.Reload(AcmeConfig("https://moved.example.test"))));
        var manager = CreateManager(startup, [("copilot-acme", Entry(Acme, Acme.Host))]);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeLiveAsync(models, monitor, manager, manager, http, logger);

        server.RequestsFor(Acme).ShouldContain(r => r.Uri.AbsolutePath == "/meta", "the discovery request must have been sent");
        models.GetModels("copilot-acme").ShouldBeEmpty();
        logger.Warnings.ShouldHaveSingleItem().ShouldContain("copilot-acme", Case.Sensitive);
    }

    // Only the changed instance is recomposed: another instance's discovery is neither repeated
    // (so a failure the second time could not cost it its models) nor replaced by static entries.
    [Fact]
    public async Task RecomposingAChangedInstance_LeavesAnUnchangedInstancesDiscoveryUntouched()
    {
        static PlatformConfig Config(string? workKey) => new()
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["copilot-acme"] = new() { Type = "github-copilot", Host = Acme.Host },
                ["copilot-work"] = new() { Type = "github-copilot", ApiKey = workKey },
            }
        };
        var startup = Config(workKey: null);
        var monitor = new ReloadingOptionsMonitor(startup);
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var manager = CreateManager(startup, [("copilot-acme", Entry(Acme, Acme.Host))]);
        var reloaded = false;
        var endpoints = new ChurningEndpoints(manager, () =>
        {
            if (reloaded)
                return;
            reloaded = true;
            monitor.Reload(Config("rotated"));
        });
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeLiveAsync(models, monitor, endpoints, manager, http, logger);

        reloaded.ShouldBeTrue();
        server.RequestsFor(Acme).Count(r => r.Uri.AbsolutePath == "/meta").ShouldBe(1);
        var acme = models.GetModels("copilot-acme");
        acme.ShouldNotBeEmpty();
        acme.ShouldAllBe(m => m.BaseUrl.Contains(Acme.Host, StringComparison.OrdinalIgnoreCase));
        models.GetModels("copilot-work").ShouldNotBeEmpty("the changed instance is recomposed from the latest revision");
        logger.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task FoundryDeploymentSharingABuiltInId_RegistersAheadOfTheBuiltIns_AndResolvesToFoundry()
    {
        var config = FoundryConfig(new ProviderChatConfig { Api = FoundryApi, Models = ["gpt-4o"] });
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);

        var models = await ComposeAsync(config, CreateManager(config, authEntries: []), http);

        models.GetProviders()[0].ShouldBe(FoundryInstance);
        var resolved = models.FindModel("gpt-4o").ShouldNotBeNull();
        resolved.Provider.ShouldBe(FoundryInstance);
        resolved.Api.ShouldBe(FoundryApi);
        resolved.BaseUrl.ShouldBe(FoundryEndpoint);
    }

    [Fact]
    public async Task FoundryDeploymentWithInvalidCapacity_FailsCompositionBeforeAnyFoundryModelRegisters()
    {
        var chat = new ProviderChatConfig { Api = FoundryApi, Models = ["valid-deployment", "broken-deployment"] };
        chat.ModelCapacities["broken-deployment"] = new ProviderModelCapacityConfig { ContextWindow = 1 };
        var config = FoundryConfig(chat);
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var models = new ModelRegistry();

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => ComposeIntoAsync(models, config, CreateManager(config, authEntries: []), http));

        error.Message.ShouldContain("broken-deployment");
        models.GetModels(FoundryInstance).ShouldBeEmpty();
    }

    [Fact]
    public async Task FoundryDeployments_SurviveAConfigOverlayRejectedForAnUnrelatedProvider()
    {
        var config = FoundryConfig(new ProviderChatConfig { Api = FoundryApi, Models = ["gpt-4o"] });
        config.Providers!.Remove("openai");
        // openai-completions without a base URL rejects the whole config-defined overlay.
        config.Providers!["broken-compat"] = new ProviderConfig { Chat = new ProviderChatConfig { Models = ["local-model"] } };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var models = await ComposeAsync(config, CreateManager(config, authEntries: []), http);
        using var reconciler = new ConfigDefinedModelRegistryReconciler(
            new StaticOptionsMonitor(config), models, NullLogger<ConfigDefinedModelRegistryReconciler>.Instance);

        await reconciler.StartAsync(CancellationToken.None);

        reconciler.GetActivationFailure("broken-compat").ShouldNotBeNull();
        models.FindModel("gpt-4o").ShouldNotBeNull().Provider.ShouldBe(FoundryInstance);
    }

    // Disabling one instance leaves every other instance, declared or not, as it was composed: an
    // undeclared instance is judged by its own keys, not by the whole provider section.
    [Fact]
    public async Task UnrelatedInstanceDisabledDuringComposition_LeavesUndeclaredInstancesCatalogues()
    {
        var startup = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["openai"] = new() { Type = "openai" },
            }
        };
        var live = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["openai"] = new() { Type = "openai", Enabled = false },
            }
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, startup, CreateManager(live, authEntries: []), http, live, logger);

        models.GetModels("github-copilot").ShouldNotBeEmpty();
        models.GetModels("anthropic").ShouldNotBeEmpty();
        logger.Warnings.ShouldAllBe(w => !w.Contains("github-copilot") && !w.Contains("anthropic"));
    }

    // Recomposing a changed instance composes only the declarations that back it, so another
    // declaration that became invalid meanwhile neither aborts startup nor costs its startup catalogue.
    [Fact]
    public async Task RecomposingAChangedInstance_IgnoresAnUnrelatedDeclarationThatBecameInvalid()
    {
        static PlatformConfig Config(string? workHost, int? contextWindow)
        {
            var chat = new ProviderChatConfig { Api = FoundryApi, Models = ["gpt-4o"] };
            if (contextWindow is { } window)
                chat.ModelCapacities["gpt-4o"] = new ProviderModelCapacityConfig { ContextWindow = window };
            var config = FoundryConfig(chat);
            config.Providers!.Remove("openai");
            config.Providers!["copilot-work"] = new() { Type = "github-copilot", Host = workHost };
            return config;
        }
        var live = Config(Acme.Host, contextWindow: 1);
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var logger = new RecordingLoggerFactory();
        var models = new ModelRegistry();

        await ComposeIntoAsync(models, Config(workHost: null, contextWindow: null), CreateManager(live, [("copilot-work", Entry(Acme, Acme.Host))]), http, live, logger);

        server.ShouldNotCrossTenants();
        models.GetModels("copilot-work").ShouldNotBeEmpty("the changed instance is recomposed on its tenant");
        models.GetModels("copilot-work").ShouldAllBe(m => m.BaseUrl.Contains(Acme.Host, StringComparison.OrdinalIgnoreCase));
        models.FindModel("gpt-4o").ShouldNotBeNull().Provider.ShouldBe(FoundryInstance);
    }

    // An instance withheld at startup stays without models through the config-defined overlay too:
    // its live declaration (here retyped to Foundry) has no transport until restart.
    [Fact]
    public async Task InstanceWithheldAtStartup_GetsNoModelsFromTheConfigDefinedOverlay()
    {
        static PlatformConfig Config()
        {
            var config = FoundryConfig(new ProviderChatConfig { Api = FoundryApi, Models = ["gpt-4o"] });
            config.Providers!.Remove("openai");
            config.Providers!["local"] = new() { BaseUrl = "http://localhost:1234/v1", Chat = new ProviderChatConfig { Models = ["local-model"] } };
            return config;
        }
        var startup = Config();
        startup.Providers!["work"] = new() { Type = "github-copilot" };
        var live = Config();
        live.Providers!["work"] = new()
        {
            Type = "microsoft-foundry",
            BaseUrl = FoundryEndpoint,
            Authentication = new ProviderAuthenticationConfig { Type = "entra-default" },
            Chat = new ProviderChatConfig { Api = FoundryApi, Models = ["work-deployment"] },
        };
        var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var http = new HttpClient(server);
        var withheld = new WithheldProviderInstances();
        var models = new ModelRegistry();
        await ComposeIntoAsync(models, startup, CreateManager(live, authEntries: []), http, live, withheld: withheld);
        using var reconciler = new ConfigDefinedModelRegistryReconciler(
            new StaticOptionsMonitor(live), models, apiProviders: null, withheld, NullLogger<ConfigDefinedModelRegistryReconciler>.Instance);

        await reconciler.StartAsync(CancellationToken.None);

        reconciler.GetActivationFailure("local").ShouldBeNull();
        models.FindModel("local-model").ShouldNotBeNull("the overlay applies every other declaration");
        withheld.Contains("work").ShouldBeTrue();
        models.GetModels("work").ShouldBeEmpty();
        models.FindModel("work-deployment").ShouldBeNull();
        models.FindModel("gpt-4o").ShouldNotBeNull().Provider.ShouldBe(FoundryInstance);
    }

    private const string FoundryInstance = "azure-foundry";
    private const string FoundryApi = "microsoft-foundry-responses";
    private const string FoundryEndpoint = "https://example.services.ai.azure.com/openai/v1";

    private static PlatformConfig FoundryConfig(ProviderChatConfig chat) => new()
    {
        Providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase)
        {
            [FoundryInstance] = new()
            {
                Type = "microsoft-foundry",
                BaseUrl = FoundryEndpoint,
                Authentication = new ProviderAuthenticationConfig { Type = "entra-default" },
                Chat = chat,
            },
            ["openai"] = new() { Type = "openai" },
        }
    };

    private static async Task<string> SnapshotAsync(
        PlatformConfig config,
        (string Key, Dictionary<string, object?> Entry)[] authEntries,
        bool standardTierEnabled = false)
    {
        var server = new FakeCopilotAuthorityServer(GitHub, Acme) { StandardTierEnabled = standardTierEnabled };
        using var http = new HttpClient(server);
        var manager = CreateManager(config, authEntries);

        var models = await ComposeAsync(config, manager, http);

        server.ShouldNotCrossTenants();
        return Render(models);
    }

    // The gateway's startup sequence for model catalogues. The contributors come from the same DI
    // scan the gateway uses, so this names no provider catalogue. Instances and operator-declared
    // models come from the real configuration; endpoints and credentials from the isolated auth manager.
    private static async Task<ModelRegistry> ComposeAsync(PlatformConfig config, GatewayAuthManager manager, HttpClient http)
    {
        var models = new ModelRegistry();
        await ComposeIntoAsync(models, config, manager, http);
        return models;
    }

    // A live configuration other than the revision's models a reload between capture and composition.
    // The reload is applied after the capture, as the gateway's options monitor would apply it.
    private static async Task ComposeIntoAsync(
        ModelRegistry models,
        PlatformConfig config,
        GatewayAuthManager manager,
        HttpClient http,
        PlatformConfig? liveConfig = null,
        ILoggerFactory? loggerFactory = null,
        WithheldProviderInstances? withheld = null)
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        var monitor = new ReloadingOptionsMonitor(config);
        using var source = new PlatformConfigProviderConfigurationRevisionSource(monitor);
        var revision = source.Capture();
        if (liveConfig is not null)
            monitor.Reload(liveConfig);
        var composition = new ProviderModelCatalogComposition(
            services.GetRequiredService<ModelCatalogComposer>(),
            revision,
            source,
            manager,
            manager,
            new SingleClientFactory(http),
            loggerFactory ?? NullLoggerFactory.Instance,
            withheld ?? new WithheldProviderInstances());

        await new ProviderCatalogStartupService(composition, models).StartingAsync(CancellationToken.None);
    }

    // Composes against a monitor the test reloads while composition runs, with the given endpoint
    // and credential ports, as the gateway's startup composition would.
    private static async Task ComposeLiveAsync(
        ModelRegistry models,
        ReloadingOptionsMonitor monitor,
        IProviderEndpointResolver endpoints,
        GatewayAuthManager credentials,
        HttpClient http,
        ILoggerFactory loggerFactory)
    {
        using var services = new ServiceCollection().AddProviderContributors().BuildServiceProvider();
        using var source = new PlatformConfigProviderConfigurationRevisionSource(monitor);
        var composition = new ProviderModelCatalogComposition(
            services.GetRequiredService<ModelCatalogComposer>(),
            source.Capture(),
            source,
            endpoints,
            credentials,
            new SingleClientFactory(http),
            loggerFactory,
            new WithheldProviderInstances());

        await composition.ComposeAsync(models);
    }

    // Applies a reload while the first matching request is in flight, after every lookup it used.
    private sealed class ReloadOnFirstRequest(HttpMessageHandler inner, Func<HttpRequestMessage, bool> matches, Action reload)
        : DelegatingHandler(inner)
    {
        private int _fired;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (matches(request) && Interlocked.Exchange(ref _fired, 1) == 0)
                reload();
            return base.SendAsync(request, cancellationToken);
        }
    }

    // Reloads the configuration on every endpoint lookup, as an operator editing the instance
    // throughout startup would.
    private sealed class ChurningEndpoints(IProviderEndpointResolver inner, Action edit) : IProviderEndpointResolver
    {
        public string? GetApiEndpoint(string providerInstance)
        {
            edit();
            return inner.GetApiEndpoint(providerInstance);
        }
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _warnings = new();

        public IReadOnlyList<string> Warnings => _warnings.ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(_warnings);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Logger(System.Collections.Concurrent.ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning && formatter(state, exception).Contains("catalogue composition", StringComparison.Ordinal))
                    warnings.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static string Render(ModelRegistry models)
    {
        var builder = new StringBuilder();
        var providers = models.GetProviders();
        builder.Append("providers: ").AppendJoin(", ", providers).Append('\n');
        foreach (var provider in providers)
        {
            foreach (var model in models.GetModels(provider))
                builder.Append(provider).Append('|').Append(Describe(model)).Append('\n');
        }

        builder.Append("unqualified resolution:\n");
        var ids = providers
            .SelectMany(p => models.GetModels(p).Select(m => m.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var owner = providers.First(p => models.GetModels(p)
                .Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)));
            builder.Append(id).Append(" -> ").Append(owner).Append('\n');
        }

        return builder.ToString();
    }

    private static string Describe(LlmModel model)
    {
        var headers = model.Headers is null
            ? "-"
            : string.Join(";", model.Headers.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => $"{h.Key}={NormalizeHeader(h.Key, h.Value)}"));
        var compat = model.Compat is null ? "-" : JsonSerializer.Serialize(model.Compat);
        return string.Join('|',
            model.Id,
            model.Name,
            model.Api,
            model.Provider,
            model.BaseUrl,
            $"reasoning={model.Reasoning}",
            $"input={string.Join(",", model.Input)}",
            $"cost={model.Cost.Input}/{model.Cost.Output}/{model.Cost.CacheRead}/{model.Cost.CacheWrite}",
            $"ctx={model.ContextWindow}({model.ContextWindowSource})",
            $"max={model.MaxTokens}({model.MaxTokensSource})",
            $"xhigh={model.SupportsExtraHighThinking}",
            $"extctx={model.SupportsExtendedContextWindow}",
            $"headers={headers}",
            $"compat={compat}");
    }

    // The discovery headers carry a per-process interaction id and the host OS token; both vary
    // between runs and runners, so they are masked rather than letting the snapshot flake.
    private static string NormalizeHeader(string key, string value)
        => key switch
        {
            "X-Interaction-Id" => "<interaction-id>",
            "User-Agent" => System.Text.RegularExpressions.Regex.Replace(value, @"\((win32|linux|darwin) ", "(<os> "),
            _ => value
        };

    private static void AssertMatchesGolden(string scenario, string actual)
    {
        var goldenPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProviderCatalog", $"{scenario}.snapshot.txt");
        var expected = File.Exists(goldenPath) ? File.ReadAllText(goldenPath).ReplaceLineEndings("\n") : string.Empty;
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            // Written beside the golden copy so a reviewer can diff it; never written over the source.
            Directory.CreateDirectory(Path.GetDirectoryName(goldenPath) ?? AppContext.BaseDirectory);
            File.WriteAllText(Path.ChangeExtension(goldenPath, ".actual.txt"), actual);
        }

        actual.ShouldBe(expected, $"Registry snapshot '{scenario}' changed. See {Path.ChangeExtension(goldenPath, ".actual.txt")}.");
    }

    private static Dictionary<string, object?> Entry(FakeCopilotTenant tenant, string? host)
    {
        var entry = new Dictionary<string, object?>
        {
            ["type"] = "oauth",
            ["refresh"] = tenant.GitHubToken,
            ["access"] = tenant.CopilotToken,
            ["expires"] = 4_102_444_800_000L,
            ["endpoint"] = tenant.ApiEndpoint,
        };
        if (host is not null)
            entry["host"] = host;
        return entry;
    }

    private static GatewayAuthManager CreateManager(
        PlatformConfig config,
        (string Key, Dictionary<string, object?> Entry)[] authEntries)
    {
        var fileSystem = new MockFileSystem();
        var root = Path.Combine(Path.GetTempPath(), "botnexus", "provider-catalog-characterisation");
        fileSystem.Directory.CreateDirectory(root);
        var authFilePath = Path.Combine(root, "auth.json");
        fileSystem.File.WriteAllText(authFilePath, JsonSerializer.Serialize(authEntries.ToDictionary(e => e.Key, e => e.Entry)));

        var manager = new GatewayAuthManager(
            new StaticOptionsMonitor(WithoutAmbientCredentials(config)),
            NullLogger<GatewayAuthManager>.Instance,
            fileSystem,
            NullProviderHealthObserver.Instance);
        SetField(manager, "_authFilePath", authFilePath);
        SetField(manager, "_legacyAuthFilePath", Path.Combine(root, "missing-legacy.json"));
        return manager;
    }

    // Every provider the composition could ask for a key gets an explicit blank declaration, so an
    // ambient key on the machine (ANTHROPIC_API_KEY, OPENAI_API_KEY, GITHUB_TOKEN, ...) can never
    // start a live discovery call. Only the credential view changes: the composition still sees the
    // original configuration, and a declared blank resolves to the same "no key" as a clean machine.
    private static readonly string[] CanonicalProviderKeys =
        ["github-copilot", "copilot", "anthropic", "openai", "github-models", "integration-mock"];

    private static PlatformConfig WithoutAmbientCredentials(PlatformConfig config)
    {
        var providers = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, provider) in config.Providers ?? [])
        {
            var copy = JsonSerializer.Deserialize<ProviderConfig>(JsonSerializer.Serialize(provider)) ?? new ProviderConfig();
            copy.ApiKey ??= string.Empty;
            providers[name] = copy;
        }
        // The canonical Copilot instance and its legacy alias share one declaration; a blank added
        // under the other name would shadow the declared one.
        var copilotDeclared = providers.ContainsKey("copilot") || providers.ContainsKey("github-copilot");
        foreach (var key in CanonicalProviderKeys)
        {
            if (copilotDeclared && key is "copilot" or "github-copilot")
                continue;
            providers.TryAdd(key, new ProviderConfig { ApiKey = string.Empty });
        }
        return new PlatformConfig { Providers = providers };
    }

    private static void SetField(GatewayAuthManager manager, string field, string value)
    {
        var info = typeof(GatewayAuthManager).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance);
        info.ShouldNotBeNull();
        info.SetValue(manager, value);
    }

    private sealed class ReloadingOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        private Action<PlatformConfig, string?>? _listener;

        public PlatformConfig CurrentValue { get; private set; } = value;
        public PlatformConfig Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener)
        {
            _listener += listener;
            return null;
        }

        public void Reload(PlatformConfig config)
        {
            CurrentValue = config;
            _listener?.Invoke(config, null);
        }
    }

    private sealed class StaticOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue => value;
        public PlatformConfig Get(string? name) => value;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }
}
