using System.CommandLine;
using System.Net;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Cli;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// #4789: the CLI half of GHE.com support. Every network call goes through an in-memory fake that
/// serves github.com and two GHE.com tenants, so the login → persist → reload → refresh →
/// whoami/quota/models/test chain can be checked for requests that cross hosts or instances.
/// </summary>
public sealed class CopilotGheAuthorityCliTests : IDisposable
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");

    private readonly string _home = Path.Combine(Path.GetTempPath(), $"botnexus-copilot-ghe-{Guid.NewGuid():N}");
    private readonly FakeCopilotAuthorityServer _server = new(GitHub, Acme, Contoso);

    public CopilotGheAuthorityCliTests()
    {
        Directory.CreateDirectory(_home);
    }

    [Fact]
    public async Task Login_subcommand_passes_host_option_to_setup()
    {
        await WriteConfigAsync(("copilot-acme", Contoso.Host));
        CopilotAuthority? signedInTo = null;
        var launcher = new CapturingSetupLauncher();
        var setup = Setup(login: (authority, _) =>
        {
            signedInTo = authority;
            return Task.FromResult<OAuthCredentials?>(null);
        });
        var contributor = new CopilotProviderCliContributor(
            setup,
            new CopilotDiagnostics(new SpectreProviderCliDisplay(), Store, Configuration, Transport()),
            new CliProviderHome());
        var verbose = new Option<bool>("--verbose");
        var target = new Option<string?>("--target");
        var root = new RootCommand();
        root.AddGlobalOption(verbose);
        root.AddGlobalOption(target);
        root.AddCommand(contributor.BuildCommand(new ProviderCliContext(verbose, target, launcher)));

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme", "--host", "acme.ghe.com", "--target", _home])).ShouldBe(0);
        await SignInWithLaunchAsync(launcher.Launch.ShouldNotBeNull());
        signedInTo.ShouldBe(CopilotAuthority.From(Acme.Host));

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme", "--target", _home])).ShouldBe(0);
        var reloginLaunch = launcher.Launch.ShouldNotBeNull();
        reloginLaunch.Instance.ShouldBe("copilot-acme");
        reloginLaunch.ProviderType.ShouldBe("github-copilot");
        await SignInWithLaunchAsync(reloginLaunch);
        signedInTo.ShouldBe(CopilotAuthority.From(Contoso.Host));
    }

    [Fact]
    public async Task Login_authority_prefers_explicit_host_then_saved_host_then_github()
    {
        await WriteConfigAsync(("copilot-acme", "acme.ghe.com"));

        CopilotProviderSetup.ResolveLoginAuthority(await SavedHostAsync("copilot-acme"), "copilot-acme", "HTTPS://Contoso.GHE.com", out _)
            .ShouldBe(CopilotAuthority.From("contoso.ghe.com"));
        CopilotProviderSetup.ResolveLoginAuthority(await SavedHostAsync("COPILOT-ACME"), "COPILOT-ACME", null, out _)
            .ShouldBe(CopilotAuthority.From("acme.ghe.com"));
        CopilotProviderSetup.ResolveLoginAuthority(await SavedHostAsync("copilot-new"), "copilot-new", null, out _)
            .ShouldBe(CopilotAuthority.GitHub);
    }

    [Fact]
    public async Task Saved_host_for_canonical_instance_is_found_under_the_legacy_copilot_key()
    {
        await WriteConfigAsync(("copilot", Acme.Host));

        (await SavedHostAsync("github-copilot")).ShouldBe(Acme.Host);
    }

    [Fact]
    public async Task Saved_host_is_read_from_the_sqlite_store_when_the_json_projection_is_absent()
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(
            """{"providers":{"copilot-acme":{"type":"github-copilot","host":"acme.ghe.com"}}}""").ShouldNotBeNull().AsObject();
        await ConfigStoreBootstrap.PopulateAsync(StorePath, root);
        File.Exists(Path.Combine(_home, "config.json")).ShouldBeFalse();

        var savedHost = await SavedHostAsync("copilot-acme");

        CopilotProviderSetup.ResolveLoginAuthority(savedHost, "copilot-acme", null, out _)
            .ShouldBe(CopilotAuthority.From(Acme.Host));
    }

    [Theory]
    [InlineData("ghe.com")]
    [InlineData("acme.ghe.com.evil")]
    [InlineData("http://acme.ghe.com")]
    [InlineData("https://acme.ghe.com/path")]
    // Split so the tracked-file email scan does not read the userinfo case as an address.
    [InlineData("https://user" + "@acme.ghe.com")]
    [InlineData("acme.ghe.com:8443")]
    public void Login_authority_rejects_invalid_explicit_or_saved_host(string host)
    {
        CopilotProviderSetup.ResolveLoginAuthority(null, "copilot-acme", host, out var explicitError).ShouldBeNull();
        explicitError.ShouldNotBeNull().ShouldContain("--host");

        CopilotProviderSetup.ResolveLoginAuthority(host, "copilot-acme", null, out var savedError).ShouldBeNull();
        savedError.ShouldNotBeNull().ShouldContain("copilot-acme");
    }

    [Fact]
    public async Task Enterprise_chain_stays_on_its_own_tenant_from_login_to_model_request()
    {
        await WriteAuthAsync(new()
        {
            ["github-copilot"] = Entry(GitHub, host: null),
            ["copilot-contoso"] = Entry(Contoso, host: Contoso.Host),
        });
        var originalOthers = await ReadAuthAsync();
        string? verificationUri = null;

        await WriteConfigAsync(("copilot-contoso", Contoso.Host));

        var saved = await LoginThroughWizardAsync(
            "copilot-acme",
            CopilotAuthority.From(Acme.Host),
            (uri, _) => { verificationUri = uri; return Task.CompletedTask; });

        saved.Authority.ShouldBe(CopilotAuthority.From(Acme.Host));
        new Uri(verificationUri.ShouldNotBeNull()).Host.ShouldBe(Acme.Host);
        (await SavedHostAsync("copilot-acme")).ShouldBe(Acme.Host);
        var entries = await ReadAuthAsync();
        entries["copilot-acme"].Host.ShouldBe(Acme.Host);
        entries["copilot-acme"].Access.ShouldBe(Acme.CopilotToken);
        entries["copilot-acme"].Endpoint.ShouldBe(Acme.ApiEndpoint);
        entries["github-copilot"].ShouldBeEquivalentTo(originalOthers["github-copilot"]);
        entries["copilot-contoso"].ShouldBeEquivalentTo(originalOthers["copilot-contoso"]);

        var transport = Transport();
        (await Diagnostics(transport).ExecuteWhoamiAsync(_home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteQuotaAsync(_home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteModelsAsync(_home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteTestAsync(_home, "copilot-acme", null, "ping", CancellationToken.None)).ShouldBe(0);

        _server.ShouldNotCrossTenants();
        _server.RequestsFor(GitHub).ShouldBeEmpty();
        _server.RequestsFor(Contoso).ShouldBeEmpty();
        var hosts = _server.Requests.Select(r => r.Uri.Host).Distinct().ToList();
        hosts.ShouldBe([Acme.Host, "api." + Acme.Host, Acme.ModelHost], ignoreOrder: true);
        _server.Requests.ShouldContain(r => r.Uri.AbsolutePath == "/copilot_internal/user");
        _server.Requests.ShouldContain(r => r.Uri.AbsolutePath == "/models");
        _server.Requests.ShouldContain(r => r.Uri.AbsolutePath == "/v1/messages" || r.Uri.AbsolutePath == "/responses" || r.Uri.AbsolutePath == "/chat/completions");
    }

    [Fact]
    public async Task Reload_refreshes_on_the_saved_tenant_and_preserves_other_instances()
    {
        await WriteAuthAsync(new()
        {
            ["copilot-acme"] = Entry(Acme, host: Acme.Host),
            ["copilot-contoso"] = Entry(Contoso, host: Contoso.Host, expired: true),
        });
        await WriteConfigAsync(("copilot-acme", Acme.Host), ("copilot-contoso", Contoso.Host));
        var acmeBefore = (await ReadAuthAsync())["copilot-acme"];

        var auth = await Resolver().LoadAsync(_home, "copilot-contoso", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.Authority.ShouldBe(CopilotAuthority.From(Contoso.Host));
        auth.CopilotSessionToken.ShouldBe(Contoso.CopilotToken);
        auth.ApiEndpoint.ShouldBe(Contoso.ApiEndpoint);
        _server.Requests.Select(r => r.Uri.ToString()).ShouldBe([$"https://api.{Contoso.Host}/copilot_internal/v2/token"]);
        _server.ShouldNotCrossTenants();
        var after = await ReadAuthAsync();
        after["copilot-contoso"].Host.ShouldBe(Contoso.Host);
        after["copilot-acme"].ShouldBeEquivalentTo(acmeBefore);
    }

    [Fact]
    public async Task Legacy_entry_without_host_remains_github_dot_com()
    {
        await WriteAuthAsync(new() { ["github-copilot"] = Entry(GitHub, host: null, expired: true) });

        var auth = await Resolver().LoadAsync(_home, "copilot", CancellationToken.None);

        auth.ShouldNotBeNull().Authority.ShouldBe(CopilotAuthority.GitHub);
        _server.Requests.Select(r => r.Uri.ToString()).ShouldBe(["https://api.github.com/copilot_internal/v2/token"]);
        var raw = await File.ReadAllTextAsync(Path.Combine(_home, "auth.json"));
        raw.ShouldNotContain("\"host\"");
    }

    [Theory]
    [InlineData("acme.ghe.com", "contoso.ghe.com")]
    [InlineData("acme.ghe.com", null)]
    [InlineData(null, "acme.ghe.com")]
    public async Task Host_mismatch_between_config_and_credential_fails_before_any_request(string? configHost, string? credentialHost)
    {
        await WriteAuthAsync(new() { ["copilot-work"] = Entry(Acme, host: credentialHost, expired: true) });
        await WriteConfigAsync(("copilot-work", configHost));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(_home, "copilot-work", CancellationToken.None));

        ex.Message.ShouldContain("provider copilot login --instance copilot-work");
        ex.Message.ShouldNotContain(Acme.GitHubToken);
        ex.Message.ShouldNotContain(Acme.CopilotToken);

        var transport = Transport();
        (await Diagnostics(transport).ExecuteWhoamiAsync(_home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteQuotaAsync(_home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteModelsAsync(_home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteTestAsync(_home, "copilot-work", null, "ping", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Enterprise_credential_with_untrusted_stored_endpoint_is_refused_without_public_fallback()
    {
        var entry = Entry(Acme, host: Acme.Host);
        entry.Endpoint = "https://api.individual.githubcopilot.com";
        await WriteAuthAsync(new() { ["copilot-acme"] = entry });
        await WriteConfigAsync(("copilot-acme", Acme.Host));

        await Should.ThrowAsync<CopilotEndpointValidationException>(
            () => Resolver().LoadAsync(_home, "copilot-acme", CancellationToken.None));

        (await Diagnostics(Transport()).ExecuteModelsAsync(_home, "copilot-acme", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://copilot-api.acme.ghe.com")]
    [InlineData("https://copilot-api.acme.ghe.com.")]
    [InlineData("https://COPILOT-API.Acme.GHE.com/")]
    public async Task GitHub_credential_with_a_cached_tenant_endpoint_is_refused_before_models_or_test(string endpoint)
    {
        var entry = Entry(GitHub, host: null);
        entry.Endpoint = endpoint;
        await WriteAuthAsync(new() { ["github-copilot"] = entry });

        await Should.ThrowAsync<CopilotEndpointValidationException>(
            () => Resolver().LoadAsync(_home, "github-copilot", CancellationToken.None));

        var transport = Transport();
        (await Diagnostics(transport).ExecuteModelsAsync(_home, "github-copilot", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteTestAsync(_home, "github-copilot", null, "ping", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Failed_relogin_leaves_existing_credentials_untouched()
    {
        await WriteAuthAsync(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"));
        _server.TokenExchangeStatus = HttpStatusCode.Forbidden;

        await Should.ThrowAsync<Exception>(() => LoginThroughWizardAsync("copilot-acme", CopilotAuthority.From(Contoso.Host)));

        (await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"))).ShouldBe(before);
        _server.RequestsFor(Acme).ShouldBeEmpty();
    }

    [Fact]
    public async Task Relogin_to_a_different_host_runs_a_fresh_flow_and_never_reuses_the_old_tokens()
    {
        await WriteAuthAsync(new() { ["copilot-work"] = Entry(Acme, host: Acme.Host) });

        await WriteConfigAsync(("copilot-work", Acme.Host));

        await LoginThroughWizardAsync("copilot-work", CopilotAuthority.From(Contoso.Host));

        var entry = (await ReadAuthAsync())["copilot-work"];
        entry.Host.ShouldBe(Contoso.Host);
        entry.Refresh.ShouldBe(Contoso.GitHubToken);
        entry.Access.ShouldBe(Contoso.CopilotToken);
        (await SavedHostAsync("copilot-work")).ShouldBe(Contoso.Host);
        _server.ShouldNotCrossTenants();
        _server.RequestsFor(Acme).ShouldBeEmpty();
        _server.Requests.ShouldContain(r => r.Uri.ToString() == $"https://{Contoso.Host}/login/device/code");
    }

    [Fact]
    public async Task GitHub_login_writes_no_host_so_legacy_shape_is_unchanged()
    {
        await LoginThroughWizardAsync("github-copilot", CopilotAuthority.GitHub);

        var raw = await File.ReadAllTextAsync(Path.Combine(_home, "auth.json"));
        raw.ShouldNotContain("\"host\"");
        _server.ShouldNotCrossTenants();
        _server.Requests.Select(r => r.Uri.Host).Distinct().ShouldBe(["github.com", "api.github.com"], ignoreOrder: true);
    }

    [Fact]
    public async Task Sign_in_is_staged_and_not_written_until_the_host_binding_is_saved()
    {
        await WriteAuthAsync(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"));
        var session = await Setup().ForHost(Contoso.Host)
            .BeginAsync(new ProviderSetupRequest("copilot-acme", _home), CancellationToken.None);

        var result = await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None);

        result.ShouldNotBeNull().AdditionalSettings.ShouldContain(s => s.Key == "host" && Equals(s.Value, Contoso.Host));
        (await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"))).ShouldBe(before);
    }

    [Fact]
    public async Task Failed_config_write_does_not_commit_the_staged_sign_in()
    {
        await WriteAuthAsync(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"));
        // An invalid host on another instance fails whole-document validation, so the write is rejected.
        await WriteConfigAsync(("copilot-acme", Acme.Host), ("copilot-other", "acme.ghe.com.evil"));

        var (exit, _) = await RunWizardAsync("copilot-acme", CopilotAuthority.From(Contoso.Host));

        exit.ShouldNotBe(0);
        (await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"))).ShouldBe(before);
        _server.Requests.ShouldContain(r => r.Uri.Host == Contoso.Host);
    }

    private string StorePath => Path.Combine(_home, ConfigStoreBootstrap.StoreFileName);

    private static readonly AuthFileCredentialStore Store = new();

    private static readonly CliProviderConfigurationReader Configuration = new();

    private Task<string?> SavedHostAsync(string instance)
        => CopilotProviderInstance.ReadSavedHostAsync(Configuration, _home, instance, CancellationToken.None);

    private CopilotProviderSetup Setup(Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>>? login = null)
        => new(
            Store,
            Configuration,
            new SpectreProviderCliDisplay(),
            requestedHost: null,
            login ?? (async (authority, token) => await CopilotOAuth.LoginAsync(
                Http(), authority, null, static (_, _) => Task.CompletedTask, static (_, _) => Task.CompletedTask, null, token)),
            (credentials, token) => CopilotOAuth.RefreshAsync(Http(), credentials, token));

    // Signs in through a launch the login subcommand handed to the host, as the wizard would.
    private async Task SignInWithLaunchAsync(ProviderSetupLaunch launch)
    {
        var session = await launch.Setup.BeginAsync(new ProviderSetupRequest(launch.Instance, launch.Home), CancellationToken.None);
        (await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None)).ShouldBeNull();
    }

    // Drives the real setup wizard: the Copilot session stages the sign-in and commits it only
    // after the wizard has written the host binding. Returns the Copilot session it exchanged.
    private async Task<OAuthCredentials> LoginThroughWizardAsync(
        string instance, CopilotAuthority authority, Func<string, string?, Task>? onAuth = null)
    {
        var (exit, exchanged) = await RunWizardAsync(instance, authority, onAuth);
        exit.ShouldBe(0);
        return exchanged.ShouldNotBeNull();
    }

    private async Task<(int Exit, OAuthCredentials? Exchanged)> RunWizardAsync(
        string instance, CopilotAuthority authority, Func<string, string?, Task>? onAuth = null)
    {
        OAuthCredentials? exchanged = null;
        var setup = new CopilotProviderSetup(
            Store,
            Configuration,
            new SpectreProviderCliDisplay(),
            authority.Value,
            async (signInAuthority, token) => await CopilotOAuth.LoginAsync(
                Http(), signInAuthority, null, static (_, _) => Task.CompletedTask, onAuth ?? (static (_, _) => Task.CompletedTask), null, token),
            async (credentials, token) => exchanged = await CopilotOAuth.RefreshAsync(Http(), credentials, token));
        // Enter accepts the first catalogue model the github.com sign-in offers as the default.
        using var services = new ServiceCollection()
            .AddSingleton<IProviderCliDisplay>(new ScriptedProviderCliDisplay())
            .AddProviderCli()
            .BuildServiceProvider();
        var wizard = services.GetRequiredService<ProviderSetupWizard>();

        var exit = await wizard.RunAsync(new ProviderSetupLaunch(setup, instance, "github-copilot", _home, Verbose: false), CancellationToken.None);
        return (exit, exchanged);
    }

    private HttpClient Http() => new(_server, disposeHandler: false);

    private CopilotCliTransport Transport() => new(
        timeout => new HttpClient(_server, disposeHandler: false) { Timeout = timeout },
        (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct));

    private CopilotDiagnostics Diagnostics(CopilotCliTransport transport)
        => new(new SpectreProviderCliDisplay(), Store, Configuration, transport);

    private CopilotCredentialResolver Resolver()
        => new(Store, Configuration, (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct));

    private sealed class CapturingSetupLauncher : IProviderSetupLauncher
    {
        public ProviderSetupLaunch? Launch { get; private set; }

        public Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken)
        {
            Launch = launch;
            return Task.FromResult(0);
        }
    }


    private static AuthFileCredentialStore.AuthFileEntry Entry(FakeCopilotTenant tenant, string? host, bool expired = false) => new()
    {
        Type = "oauth",
        Refresh = tenant.GitHubToken,
        Access = tenant.CopilotToken,
        Expires = expired ? 1 : DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        Endpoint = tenant.ApiEndpoint,
        Host = host
    };

    private static readonly JsonSerializerOptions AuthJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private Task WriteAuthAsync(Dictionary<string, AuthFileCredentialStore.AuthFileEntry> entries)
        => File.WriteAllTextAsync(Path.Combine(_home, "auth.json"), JsonSerializer.Serialize(entries, AuthJson));

    private async Task<Dictionary<string, AuthFileCredentialStore.AuthFileEntry>> ReadAuthAsync()
        => JsonSerializer.Deserialize<Dictionary<string, AuthFileCredentialStore.AuthFileEntry>>(
               await File.ReadAllTextAsync(Path.Combine(_home, "auth.json")), AuthJson)
           ?? throw new InvalidOperationException("auth.json was empty.");

    private Task WriteConfigAsync(params (string Instance, string? Host)[] providers)
    {
        var json = new System.Text.Json.Nodes.JsonObject();
        foreach (var (instance, host) in providers)
        {
            var provider = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "github-copilot",
                ["enabled"] = true,
                ["apiKey"] = $"auth:{instance}"
            };
            if (host is not null)
                provider["host"] = host;
            json[instance] = provider;
        }

        var root = new System.Text.Json.Nodes.JsonObject { ["providers"] = json };
        return File.WriteAllTextAsync(Path.Combine(_home, "config.json"), root.ToJsonString());
    }

    public void Dispose()
    {
        _server.Dispose();
        if (File.Exists(StorePath))
            ConfigStoreBootstrap.ReleaseConnections(StorePath);
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }
}
