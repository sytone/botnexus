using System.IO.Abstractions.TestingHelpers;
using System.Reflection;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Discovery;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core.ProviderServices;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Gateway.Abstractions.Providers;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// #4789: a Copilot instance is bound to one authentication authority (github.com or a GHE.com
/// tenant). These tests drive the real <see cref="GatewayAuthManager"/> against an in-memory
/// auth file and the fake authority server, and prove no credential crosses authorities.
/// </summary>
public sealed class GatewayAuthManagerCopilotAuthorityTests : IDisposable
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");

    private readonly MockFileSystem _fileSystem = new();
    private readonly string _authFilePath;
    private readonly FakeCopilotAuthorityServer _server = new(GitHub, Acme, Contoso);
    private readonly HttpClient _http;

    public GatewayAuthManagerCopilotAuthorityTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "botnexus", "gateway-authority-tests");
        _fileSystem.Directory.CreateDirectory(root);
        _authFilePath = Path.Combine(root, "auth.json");
        _http = new HttpClient(_server);
    }

    public void Dispose() => _http.Dispose();

    [Fact]
    public async Task LegacyEntryWithoutHost_IsGitHubDotCom_AndKeepsItsOnDiskShape()
    {
        WriteAuth(("github-copilot", Entry(GitHub, host: null, expired: true)));
        var manager = CreateManager(Config(("github-copilot", null)));

        (await manager.GetApiKeyAsync("github-copilot")).ShouldBe(GitHub.CopilotToken);
        manager.GetConfiguredCopilotAuthority("github-copilot").ShouldBe(CopilotAuthority.GitHub);

        _server.Requests.ShouldHaveSingleItem().Uri.ToString().ShouldBe("https://api.github.com/copilot_internal/v2/token");
        ReadAuth()["github-copilot"].TryGetProperty("host", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task EnterpriseEntry_RefreshesThroughItsOwnTenant_AndPreservesTheHost()
    {
        WriteAuth(("copilot-acme", Entry(Acme, Acme.Host, expired: true)));
        var manager = CreateManager(Config(("copilot-acme", Acme.Host)));

        (await manager.GetApiKeyAsync("copilot-acme")).ShouldBe(Acme.CopilotToken);

        _server.Requests.ShouldHaveSingleItem().Uri.ToString().ShouldBe("https://api.acme.ghe.com/copilot_internal/v2/token");
        var persisted = ReadAuth()["copilot-acme"];
        persisted.GetProperty("host").GetString().ShouldBe("acme.ghe.com");
        persisted.GetProperty("endpoint").GetString().ShouldBe(Acme.ApiEndpoint);
        manager.GetApiEndpoint("copilot-acme").ShouldBe(Acme.ApiEndpoint);
    }

    [Theory]
    [InlineData("contoso.ghe.com", "acme.ghe.com")]
    [InlineData(null, "acme.ghe.com")]
    [InlineData("acme.ghe.com", null)]
    public async Task HostMismatchBetweenConfigAndCredential_FailsClosedBeforeAnyRequest(string? configHost, string? entryHost)
    {
        WriteAuth(("copilot-x", Entry(Acme, entryHost, expired: true)));
        var manager = CreateManager(Config(("copilot-x", configHost)));

        var outcome = await manager.ResolveCredentialAsync("copilot-x");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe("CopilotAuthorityMismatch");
        (outcome.ErrorMessage ?? string.Empty).ShouldNotContain("acme");
        (outcome.ErrorMessage ?? string.Empty).ShouldNotContain("contoso");
        (await manager.GetApiKeyAsync("copilot-x")).ShouldBeNull();
        manager.GetApiEndpoint("copilot-x").ShouldBeNull();
        manager.ResolveCopilotAccountCredential("copilot-x").ShouldBeNull();
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void EnterpriseEndpoint_DefaultsToTheTenant_AndRejectsForeignEndpoints()
    {
        WriteAuth(
            ("acme-default", Entry(Acme, Acme.Host, expired: false, endpoint: null)),
            ("acme-foreign", Entry(Acme, Acme.Host, expired: false, endpoint: "https://api.individual.githubcopilot.com")),
            ("acme-other-tenant", Entry(Acme, Acme.Host, expired: false, endpoint: "https://copilot-api.contoso.ghe.com")));
        var config = Config(("acme-default", Acme.Host), ("acme-foreign", Acme.Host), ("acme-other-tenant", Acme.Host));
        var manager = CreateManager(config);

        manager.GetApiEndpoint("acme-default").ShouldBe("https://copilot-api.acme.ghe.com");
        manager.GetApiEndpoint("acme-foreign").ShouldBeNull();
        manager.GetApiEndpoint("acme-other-tenant").ShouldBeNull();
        McpBinding(config, manager, "acme-foreign").Endpoint.ShouldBe("https://copilot-api.acme.ghe.com/mcp");
        McpBinding(config, manager, "acme-default").Endpoint.ShouldStartWith("https://copilot-api.acme.ghe.com");
    }

    // The transport compares this against the endpoint each model was registered with, so a model
    // registered before `login --host` moved the instance cannot carry the new tenant's token.
    [Fact]
    public async Task ExecutionOptions_CarryTheCredentialAuthority_OnlyForCopilotInstances()
    {
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: false)),
            ("copilot-acme", Entry(Acme, Acme.Host, expired: false)));
        var manager = CreateManager(Config(("github-copilot", null), ("copilot-acme", Acme.Host)));

        var acme = await manager.CreateExecutionOptionsAsync("copilot-acme");
        var publicOptions = await manager.CreateExecutionOptionsAsync("github-copilot");
        var other = await manager.CreateExecutionOptionsAsync("anthropic");

        acme.ApiKey.ShouldBe(Acme.CopilotToken);
        acme.Metadata.ShouldNotBeNull()[CopilotExecutionAuthority.MetadataKey].ShouldBe(CopilotAuthority.From(Acme.Host));
        publicOptions.Metadata.ShouldNotBeNull()[CopilotExecutionAuthority.MetadataKey].ShouldBe(CopilotAuthority.GitHub);
        (other.Metadata ?? []).ShouldNotContainKey(CopilotExecutionAuthority.MetadataKey);
    }

    [Fact]
    public async Task AuthRetry_AfterHostChange_PairsEachAttemptsTokenWithItsOwnAuthority()
    {
        WriteAuth(("copilot-team", Entry(Acme, Acme.Host, expired: false)));
        var config = Config(("copilot-team", Acme.Host));
        var manager = CreateManager(config);
        var attempts = new List<BotNexus.Agent.Providers.Core.ProviderExecutionOptions>();

        var result = await manager.InvokeWithAuthRetryAsync(
            "copilot-team",
            baseOptions: null,
            (options, _) =>
            {
                attempts.Add(options);
                if (attempts.Count > 1)
                    return Task.FromResult("ok");
                // Relogin to another tenant lands between the rejected attempt and the retry.
                config.Providers.ShouldNotBeNull()["copilot-team"].Host = Contoso.Host;
                WriteAuth(("copilot-team", Entry(Contoso, Contoso.Host, expired: false)));
                throw new BotNexus.Agent.Providers.Core.ProviderAuthenticationException("rejected", 401, "copilot-team");
            });

        result.ShouldBe("ok");
        attempts.Count.ShouldBe(2);
        attempts[0].ApiKey.ShouldBe(Acme.CopilotToken);
        attempts[0].Metadata.ShouldNotBeNull()[CopilotExecutionAuthority.MetadataKey].ShouldBe(CopilotAuthority.From(Acme.Host));
        attempts[1].ApiKey.ShouldBe(Contoso.CopilotToken);
        attempts[1].Metadata.ShouldNotBeNull()[CopilotExecutionAuthority.MetadataKey].ShouldBe(CopilotAuthority.From(Contoso.Host));
    }

    [Fact]
    public async Task CopilotMcpToken_AfterHostChange_IsWithheldFromTheEndpointBoundBeforeIt()
    {
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: false)),
            ("copilot-team", Entry(Acme, Acme.Host, expired: false)));
        var config = Config(("github-copilot", null), ("copilot-team", Acme.Host));
        var manager = CreateManager(config);
        var acmeBinding = McpBinding(config, manager, "copilot-team");
        var publicBinding = McpBinding(config, manager, "github-copilot");

        (await acmeBinding.GetCredentialAsync(CancellationToken.None)).ShouldBe(Acme.CopilotToken);
        (await publicBinding.GetCredentialAsync(CancellationToken.None)).ShouldBe(GitHub.CopilotToken);
        // A binding carries its own instance's endpoint, so the public instance can never be pointed
        // at the tenant's endpoint through the service contract.
        publicBinding.Endpoint.ShouldNotBe(acmeBinding.Endpoint);

        // The tool captured Acme's endpoint; the instance is then re-authorised against Contoso.
        config.Providers.ShouldNotBeNull()["copilot-team"].Host = Contoso.Host;
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: false)),
            ("copilot-team", Entry(Contoso, Contoso.Host, expired: false)));
        manager.InvalidateCache();

        (await acmeBinding.GetCredentialAsync(CancellationToken.None)).ShouldBeNull();
        var rebound = McpBinding(config, manager, "copilot-team");
        rebound.Endpoint.ShouldNotBe(acmeBinding.Endpoint);
        (await rebound.GetCredentialAsync(CancellationToken.None)).ShouldBe(Contoso.CopilotToken);
    }

    [Theory]
    [InlineData("https://copilot-api.acme.ghe.com")]
    [InlineData("https://copilot-api.acme.ghe.com.")]
    public async Task CopilotMcpToken_GitHubDotComInstanceConfiguredWithATenantBaseUrl_IsWithheld(string tenantBaseUrl)
    {
        var config = Config(("github-copilot", null));
        var provider = config.Providers.ShouldNotBeNull()["github-copilot"];
        provider.BaseUrl = tenantBaseUrl;
        provider.ApiKey = "declared-public-key";
        var manager = CreateManager(config);

        var binding = McpBinding(config, manager, "github-copilot");
        new Uri(binding.Endpoint).Host.ShouldStartWith("copilot-api.acme.ghe.com");
        (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task ExecutionOptions_GitHubDotComConfigWithTenantCredential_SendBlankKeyToSuppressAmbientFallback()
    {
        WriteAuth(("github-copilot", Entry(Acme, Acme.Host, expired: false)));
        var manager = CreateManager(Config(("github-copilot", null)));

        var options = await manager.CreateExecutionOptionsAsync("github-copilot");

        options.ApiKey.ShouldBe(string.Empty);
        (options.Metadata ?? []).ShouldNotContainKey(CopilotExecutionAuthority.MetadataKey);
        _server.Requests.ShouldBeEmpty();
    }

    // `login --host contoso.ghe.com` completes while an Acme refresh is in flight. The refreshed Acme
    // token is superseded and must not be labelled with, or sent under, Contoso's authority.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostChangeDuringRefresh_SupersededTokenIsNeverBoundToTheNewAuthority(bool mcp)
    {
        WriteAuth(("copilot-team", Entry(Acme, Acme.Host, expired: true)));
        var config = Config(("copilot-team", Acme.Host));
        GatewayAuthManager? manager = null;
        manager = CreateManager(config, async (entry, ct) =>
        {
            var refreshed = await RefreshThroughFakeServer(entry, ct);
            config.Providers.ShouldNotBeNull()["copilot-team"].Host = Contoso.Host;
            WriteAuth(("copilot-team", Entry(Contoso, Contoso.Host, expired: false)));
            manager?.InvalidateCache();
            return refreshed;
        });

        if (mcp)
        {
            // The tool binds Acme's endpoint; the refresh it triggers lands after the host moved.
            var binding = McpBinding(config, manager, "copilot-team");
            (await binding.GetCredentialAsync(CancellationToken.None)).ShouldBeNull();
        }
        else
        {
            var options = await manager.CreateExecutionOptionsAsync("copilot-team");
            options.ApiKey.ShouldBe(string.Empty);
            (options.Metadata ?? []).ShouldNotContainKey(CopilotExecutionAuthority.MetadataKey);
        }

        _server.ShouldNotCrossTenants();
    }

    [Fact]
    public void AccountCredential_CarriesTheInstanceAuthority()
    {
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: false)),
            ("copilot-acme", Entry(Acme, Acme.Host, expired: false)));
        var manager = CreateManager(Config(("github-copilot", null), ("copilot-acme", Acme.Host)));

        var publicCredential = manager.ResolveCopilotAccountCredential("github-copilot");
        publicCredential.ShouldNotBeNull();
        publicCredential.Authority.ShouldBe(CopilotAuthority.GitHub);
        publicCredential.OAuthToken.ShouldBe(GitHub.GitHubToken);

        var acmeCredential = manager.ResolveCopilotAccountCredential("copilot-acme");
        acmeCredential.ShouldNotBeNull();
        acmeCredential.Authority.Value.ShouldBe("acme.ghe.com");
        acmeCredential.OAuthToken.ShouldBe(Acme.GitHubToken);
    }

    [Fact]
    public async Task EnterpriseInstanceWithoutCredential_NeverUsesAmbientOrPublicCredentials()
    {
        WriteAuth(("github-copilot", Entry(GitHub, null, expired: false)));
        var manager = CreateManager(Config(("github-copilot", null), ("copilot-acme", Acme.Host)));

        var outcome = await manager.ResolveCredentialAsync("copilot-acme");

        outcome.Status.ShouldBe(ProviderCredentialStatus.NotConfigured);
        (await manager.GetApiKeyAsync("copilot-acme")).ShouldBeNull();
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConcurrentRefreshOfTwoTenants_PreservesEveryOtherEntry()
    {
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: false)),
            ("copilot-acme", Entry(Acme, Acme.Host, expired: true)),
            ("copilot-contoso", Entry(Contoso, Contoso.Host, expired: true)));
        var manager = CreateManager(Config(("github-copilot", null), ("copilot-acme", Acme.Host), ("copilot-contoso", Contoso.Host)));

        var keys = await Task.WhenAll(
            manager.GetApiKeyAsync("copilot-acme"),
            manager.GetApiKeyAsync("copilot-contoso"));

        keys.ShouldBe([Acme.CopilotToken, Contoso.CopilotToken]);
        var persisted = ReadAuth();
        persisted.Keys.ShouldBe(["github-copilot", "copilot-acme", "copilot-contoso"], ignoreOrder: true);
        persisted["github-copilot"].GetProperty("access").GetString().ShouldBe(GitHub.CopilotToken);
        persisted["copilot-acme"].GetProperty("host").GetString().ShouldBe(Acme.Host);
        persisted["copilot-contoso"].GetProperty("host").GetString().ShouldBe(Contoso.Host);
        persisted["copilot-contoso"].GetProperty("endpoint").GetString().ShouldBe(Contoso.ApiEndpoint);
        _server.ShouldNotCrossTenants();
    }

    [Fact]
    public async Task ReloadAfterRefresh_KeepsEachInstanceOnItsTenant_ThroughDiscovery()
    {
        WriteAuth(
            ("github-copilot", Entry(GitHub, null, expired: true)),
            ("copilot-acme", Entry(Acme, Acme.Host, expired: true)),
            ("copilot-contoso", Entry(Contoso, Contoso.Host, expired: true)));
        var config = Config(("github-copilot", null), ("copilot-acme", Acme.Host), ("copilot-contoso", Contoso.Host));
        var manager = CreateManager(config);
        foreach (var instance in new[] { "github-copilot", "copilot-acme", "copilot-contoso" })
            (await manager.GetApiKeyAsync(instance)).ShouldNotBeNull();

        // A restart/reload reads the refreshed file afresh.
        var reloaded = CreateManager(config);
        var models = new ModelRegistry();
        var discoveries = ComposeCopilotCatalog(models, config, reloaded);
        foreach (var discovery in discoveries)
            (await discovery.DiscoverModelsAsync()).ShouldNotBeNull();

        var discoveryClient = new CopilotDiscoveryClient(_http);
        foreach (var instance in new[] { "copilot-acme", "copilot-contoso" })
        {
            var credential = reloaded.ResolveCopilotAccountCredential(instance);
            credential.ShouldNotBeNull();
            (await discoveryClient.GetUserAsync(credential.OAuthToken, credential.Authority, CancellationToken.None)).ShouldNotBeNull();
        }

        _server.RequestsFor(Acme).ShouldContain(r => r.Uri.Host == "copilot-api.acme.ghe.com" && r.Bearer == Acme.CopilotToken);
        _server.RequestsFor(Contoso).ShouldContain(r => r.Uri.Host == "eu.copilot-api.contoso.ghe.com" && r.Bearer == Contoso.CopilotToken);
        _server.RequestsFor(Acme).ShouldContain(r => r.Uri.ToString() == "https://api.acme.ghe.com/copilot_internal/user");
        _server.ShouldNotCrossTenants();
    }

    [Fact]
    public void CatalogRegistration_AdvertisesPublicBuiltInsOnlyForGitHubDotComInstances()
    {
        var config = Config(("github-copilot", null), ("copilot-public", null), ("copilot-acme", Acme.Host));
        var manager = CreateManager(config);
        var models = new ModelRegistry();

        var discoveries = ComposeCopilotCatalog(models, config, manager);

        models.GetModels("github-copilot").ShouldNotBeEmpty();
        models.GetModels("copilot-public").ShouldNotBeEmpty();
        models.GetModels("copilot-acme").ShouldBeEmpty();
        discoveries.Select(d => d.ProviderKey).ShouldBe(["github-copilot", "copilot-public", "copilot-acme"], ignoreOrder: true);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void CanonicalInstanceBoundToGheDotCom_GetsNoPublicBuiltIns()
    {
        var config = Config(("github-copilot", Acme.Host));
        var models = new ModelRegistry();

        ComposeCopilotCatalog(models, config, CreateManager(config));

        models.GetModels("github-copilot").ShouldBeEmpty();
    }

    [Fact]
    public async Task EnterpriseDiscoveryWithoutCredential_ReturnsNoModelsAndSendsNothing()
    {
        var config = Config(("copilot-acme", Acme.Host));
        var manager = CreateManager(config);
        var models = new ModelRegistry();
        var discovery = ComposeCopilotCatalog(models, config, manager)
            .Single(d => d.ProviderKey == "copilot-acme");

        (await discovery.DiscoverModelsAsync()).ShouldBeNull();
        models.GetModels("copilot-acme").ShouldBeEmpty();
        _server.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("acme.ghe.com", true)]
    [InlineData("https://ACME.ghe.com", true)]
    [InlineData("github.com", true)]
    [InlineData("ghe.com", false)]
    [InlineData("acme.ghe.com.evil", false)]
    [InlineData("evilghe.com", false)]
    [InlineData("http://acme.ghe.com", false)]
    [InlineData("https://acme.ghe.com:8443", false)]
    [InlineData("https://user@acme.ghe.com", false)]
    [InlineData("https://acme.ghe.com/path", false)]
    public void Validator_AcceptsOnlyGitHubDotComOrGheDotComHosts(string host, bool valid)
    {
        var errors = PlatformConfigValidator.Validate(Config(("copilot-x", host)));

        errors.Any(e => e.Contains("providers.copilot-x.host", StringComparison.OrdinalIgnoreCase)).ShouldBe(!valid);
    }

    [Fact]
    public void Validator_RejectsHostOnNonCopilotProvider()
    {
        var config = new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["openai"] = new() { Type = "openai", Host = "acme.ghe.com" }
            }
        };

        PlatformConfigValidator.Validate(config)
            .ShouldContain(e => e.Contains("providers.openai.host", StringComparison.OrdinalIgnoreCase));
    }

    // The Copilot MCP binding the gateway hands web search, resolved through the provider-neutral
    // resolver exactly as agent tool construction does.
    private static ProviderServiceBinding McpBinding(PlatformConfig config, GatewayAuthManager manager, string instance)
        => new ProviderServiceResolver([new CopilotProviderServiceContributor()], Instances(config), manager, manager, NullLogger<ProviderServiceResolver>.Instance)
            .Resolve(ProviderServiceKinds.WebSearchMcp, instance)
            .ShouldNotBeNull();

    // Composes only the Copilot catalogue contributor over the gateway's own ports, returning its
    // discovery providers so each test drives discovery itself.
    private IReadOnlyList<IModelDiscoveryProvider> ComposeCopilotCatalog(ModelRegistry models, PlatformConfig config, GatewayAuthManager manager)
    {
        var instances = Instances(config).GetConfiguredProviderInstances();
        var composer = new ModelCatalogComposer([new CopilotModelCatalogContributor()]);
        composer.RegisterCatalogs(new ModelCatalogContext(models, instances, manager));
        return composer.CreateDiscoveryProviders(new ModelDiscoveryContext(instances, manager, manager, _ => _http, NullLoggerFactory.Instance));
    }

    private static PlatformConfigProviderInstanceSource Instances(PlatformConfig config)
        => new(new StaticOptionsMonitor(config));

    private static PlatformConfig Config(params (string Name, string? Host)[] instances)
        => new()
        {
            Providers = instances.ToDictionary(
                i => i.Name,
                i => new ProviderConfig { Type = "github-copilot", Host = i.Host },
                StringComparer.OrdinalIgnoreCase)
        };

    private static Dictionary<string, object?> Entry(FakeCopilotTenant tenant, string? host, bool expired, string? endpoint = "")
    {
        var entry = new Dictionary<string, object?>
        {
            ["type"] = "oauth",
            ["refresh"] = tenant.GitHubToken,
            ["access"] = tenant.CopilotToken,
            ["expires"] = expired ? 0L : 4_102_444_800_000L,
            ["endpoint"] = endpoint == "" ? tenant.ApiEndpoint : endpoint,
        };
        if (host is not null)
            entry["host"] = host;
        return entry;
    }

    private void WriteAuth(params (string Key, Dictionary<string, object?> Entry)[] entries)
        => _fileSystem.File.WriteAllText(_authFilePath, JsonSerializer.Serialize(entries.ToDictionary(e => e.Key, e => e.Entry)));

    private Dictionary<string, JsonElement> ReadAuth()
        => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(_fileSystem.File.ReadAllText(_authFilePath))
           ?? throw new InvalidOperationException("auth.json is empty.");

    private GatewayAuthManager CreateManager(PlatformConfig config, Func<GatewayAuthManager.AuthEntry, CancellationToken, Task<GatewayAuthManager.AuthEntry>>? refresh = null)
    {
        var manager = new GatewayAuthManager(
            new StaticOptionsMonitor(config),
            NullLogger<GatewayAuthManager>.Instance,
            _fileSystem,
            NullProviderHealthObserver.Instance,
            refresh ?? RefreshThroughFakeServer);
        SetPath(manager, "_authFilePath", _authFilePath);
        SetPath(manager, "_legacyAuthFilePath", Path.Combine(Path.GetDirectoryName(_authFilePath) ?? string.Empty, "missing-legacy.json"));
        return manager;
    }

    private Task<GatewayAuthManager.AuthEntry> RefreshThroughFakeServer(GatewayAuthManager.AuthEntry entry, CancellationToken cancellationToken)
        => GatewayAuthManager.RefreshEntryAsync(entry, (credentials, token) => CopilotOAuth.RefreshAsync(_http, credentials, token), cancellationToken);

    private static void SetPath(GatewayAuthManager manager, string field, string value)
    {
        var info = typeof(GatewayAuthManager).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance);
        info.ShouldNotBeNull();
        info.SetValue(manager, value);
    }

    private sealed class StaticOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue => value;
        public PlatformConfig Get(string? name) => value;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }
}
