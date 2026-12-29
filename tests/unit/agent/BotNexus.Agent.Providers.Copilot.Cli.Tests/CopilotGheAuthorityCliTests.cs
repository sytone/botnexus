using System.CommandLine;
using System.Net;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Agent.Providers.Core.Cli.Testing;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Cli.Tests;

/// <summary>
/// #4789: the CLI half of GHE.com support. Every network call goes through an in-memory fake that
/// serves github.com and two GHE.com tenants, so the login → persist → reload → refresh →
/// whoami/quota/models/test chain can be checked for requests that cross hosts or instances. The
/// host's credential and configuration stores are in-memory doubles; the host's own persistence
/// and setup ordering are covered by its tests.
/// </summary>
public sealed class CopilotGheAuthorityCliTests : IDisposable
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");

    private const string Home = "copilot-ghe-home";
    private readonly FakeCopilotAuthorityServer _server = new(GitHub, Acme, Contoso);
    private readonly InMemoryOAuthCredentialStore _store = new();
    private readonly InMemoryProviderConfiguration _configuration = new();

    [Fact]
    public async Task Login_subcommand_passes_host_option_to_setup()
    {
        WriteConfig(("copilot-acme", Contoso.Host));
        CopilotAuthority? signedInTo = null;
        var launcher = new CapturingSetupLauncher();
        var setup = Setup(login: (authority, _) =>
        {
            signedInTo = authority;
            return Task.FromResult<OAuthCredentials?>(null);
        });
        var contributor = new CopilotProviderCliContributor(
            setup,
            new CopilotDiagnostics(new ScriptedProviderCliDisplay(), _store, _configuration, Transport()),
            _configuration,
            new FixedProviderCliHome(Home));
        var root = ProviderCliRoot.For(contributor, launcher);

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme", "--host", "acme.ghe.com", "--target", Home])).ShouldBe(0);
        await SignInWithLaunchAsync(launcher.Launch.ShouldNotBeNull());
        signedInTo.ShouldBe(CopilotAuthority.From(Acme.Host));

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme", "--target", Home])).ShouldBe(0);
        var reloginLaunch = launcher.Launch.ShouldNotBeNull();
        reloginLaunch.Instance.ShouldBe("copilot-acme");
        reloginLaunch.ProviderType.ShouldBe("github-copilot");
        await SignInWithLaunchAsync(reloginLaunch);
        signedInTo.ShouldBe(CopilotAuthority.From(Contoso.Host));
    }

    [Theory]
    [InlineData("openai", "copilot")]
    [InlineData("github-copilot", "github-copilot")]
    [InlineData(null, "github-copilot")]
    public async Task Login_shorthand_names_the_canonical_instance_only_while_no_other_provider_owns_it(
        string? canonicalType,
        string expectedInstance)
    {
        if (canonicalType is not null)
            _configuration.Set("github-copilot", "type", canonicalType);
        _configuration.Set("copilot", "type", "github-copilot");
        var launcher = new CapturingSetupLauncher();
        var contributor = new CopilotProviderCliContributor(
            Setup(login: (_, _) => Task.FromResult<OAuthCredentials?>(null)),
            new CopilotDiagnostics(new ScriptedProviderCliDisplay(), _store, _configuration, Transport()),
            _configuration,
            new FixedProviderCliHome(Home));
        var root = ProviderCliRoot.For(contributor, launcher);

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot", "--target", Home])).ShouldBe(0);

        launcher.Launch.ShouldNotBeNull().Instance.ShouldBe(expectedInstance);
    }

    [Fact]
    public async Task Login_authority_prefers_explicit_host_then_saved_host_then_github()
    {
        WriteConfig(("copilot-acme", "acme.ghe.com"));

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
        WriteConfig(("copilot", Acme.Host));

        (await SavedHostAsync("github-copilot")).ShouldBe(Acme.Host);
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
        WriteAuth(new()
        {
            ["github-copilot"] = Entry(GitHub, host: null),
            ["copilot-contoso"] = Entry(Contoso, host: Contoso.Host),
        });
        var originalOthers = ReadAuth();
        string? verificationUri = null;

        WriteConfig(("copilot-contoso", Contoso.Host));

        var saved = await LoginThroughWizardAsync(
            "copilot-acme",
            CopilotAuthority.From(Acme.Host),
            (uri, _) => { verificationUri = uri; return Task.CompletedTask; });

        saved.Authority.ShouldBe(CopilotAuthority.From(Acme.Host));
        new Uri(verificationUri.ShouldNotBeNull()).Host.ShouldBe(Acme.Host);
        (await SavedHostAsync("copilot-acme")).ShouldBe(Acme.Host);
        var entries = ReadAuth();
        entries["copilot-acme"].Host.ShouldBe(Acme.Host);
        entries["copilot-acme"].Access.ShouldBe(Acme.CopilotToken);
        entries["copilot-acme"].Endpoint.ShouldBe(Acme.ApiEndpoint);
        entries["github-copilot"].ShouldBe(originalOthers["github-copilot"]);
        entries["copilot-contoso"].ShouldBe(originalOthers["copilot-contoso"]);

        var transport = Transport();
        (await Diagnostics(transport).ExecuteWhoamiAsync(Home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteQuotaAsync(Home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteModelsAsync(Home, "copilot-acme", CancellationToken.None)).ShouldBe(0);
        (await Diagnostics(transport).ExecuteTestAsync(Home, "copilot-acme", null, "ping", CancellationToken.None)).ShouldBe(0);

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
        WriteAuth(new()
        {
            ["copilot-acme"] = Entry(Acme, host: Acme.Host),
            ["copilot-contoso"] = Entry(Contoso, host: Contoso.Host, expired: true),
        });
        WriteConfig(("copilot-acme", Acme.Host), ("copilot-contoso", Contoso.Host));
        var acmeBefore = ReadAuth()["copilot-acme"];

        var auth = await Resolver().LoadAsync(Home, "copilot-contoso", CancellationToken.None);

        auth.ShouldNotBeNull();
        auth.Authority.ShouldBe(CopilotAuthority.From(Contoso.Host));
        auth.CopilotSessionToken.ShouldBe(Contoso.CopilotToken);
        auth.ApiEndpoint.ShouldBe(Contoso.ApiEndpoint);
        _server.Requests.Select(r => r.Uri.ToString()).ShouldBe([$"https://api.{Contoso.Host}/copilot_internal/v2/token"]);
        _server.ShouldNotCrossTenants();
        var after = ReadAuth();
        after["copilot-contoso"].Host.ShouldBe(Contoso.Host);
        after["copilot-acme"].ShouldBe(acmeBefore);
    }

    [Fact]
    public async Task Legacy_entry_without_host_remains_github_dot_com()
    {
        WriteAuth(new() { ["github-copilot"] = Entry(GitHub, host: null, expired: true) });

        var auth = await Resolver().LoadAsync(Home, "copilot", CancellationToken.None);

        auth.ShouldNotBeNull().Authority.ShouldBe(CopilotAuthority.GitHub);
        _server.Requests.Select(r => r.Uri.ToString()).ShouldBe(["https://api.github.com/copilot_internal/v2/token"]);
        _store.Saves.ShouldBe(1);
        ReadAuth()["github-copilot"].Host.ShouldBeNull();
    }

    [Theory]
    [InlineData("acme.ghe.com", "contoso.ghe.com")]
    [InlineData("acme.ghe.com", null)]
    [InlineData(null, "acme.ghe.com")]
    public async Task Host_mismatch_between_config_and_credential_fails_before_any_request(string? configHost, string? credentialHost)
    {
        WriteAuth(new() { ["copilot-work"] = Entry(Acme, host: credentialHost, expired: true) });
        WriteConfig(("copilot-work", configHost));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(Home, "copilot-work", CancellationToken.None));

        ex.Message.ShouldContain("provider copilot login --instance copilot-work");
        ex.Message.ShouldNotContain(Acme.GitHubToken);
        ex.Message.ShouldNotContain(Acme.CopilotToken);

        var transport = Transport();
        (await Diagnostics(transport).ExecuteWhoamiAsync(Home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteQuotaAsync(Home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteModelsAsync(Home, "copilot-work", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteTestAsync(Home, "copilot-work", null, "ping", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Enterprise_credential_with_untrusted_stored_endpoint_is_refused_without_public_fallback()
    {
        var entry = Entry(Acme, host: Acme.Host) with { Endpoint = "https://api.individual.githubcopilot.com" };
        WriteAuth(new() { ["copilot-acme"] = entry });
        WriteConfig(("copilot-acme", Acme.Host));

        await Should.ThrowAsync<CopilotEndpointValidationException>(
            () => Resolver().LoadAsync(Home, "copilot-acme", CancellationToken.None));

        (await Diagnostics(Transport()).ExecuteModelsAsync(Home, "copilot-acme", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://copilot-api.acme.ghe.com")]
    [InlineData("https://copilot-api.acme.ghe.com.")]
    [InlineData("https://COPILOT-API.Acme.GHE.com/")]
    public async Task GitHub_credential_with_a_cached_tenant_endpoint_is_refused_before_models_or_test(string endpoint)
    {
        var entry = Entry(GitHub, host: null) with { Endpoint = endpoint };
        WriteAuth(new() { ["github-copilot"] = entry });

        await Should.ThrowAsync<CopilotEndpointValidationException>(
            () => Resolver().LoadAsync(Home, "github-copilot", CancellationToken.None));

        var transport = Transport();
        (await Diagnostics(transport).ExecuteModelsAsync(Home, "github-copilot", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteTestAsync(Home, "github-copilot", null, "ping", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Canonical_key_owned_by_another_provider_is_refused_before_its_sign_in_is_read_or_sent()
    {
        WriteAuth(new() { ["github-copilot"] = Entry(GitHub, host: null, expired: true) });
        _configuration.Set("github-copilot", "type", "openai").Set("github-copilot", "host", Acme.Host);

        await Should.ThrowAsync<InvalidOperationException>(
            () => Resolver().LoadAsync(Home, "github-copilot", CancellationToken.None));

        var transport = Transport();
        (await Diagnostics(transport).ExecuteWhoamiAsync(Home, "github-copilot", CancellationToken.None)).ShouldBe(1);
        (await Diagnostics(transport).ExecuteModelsAsync(Home, "github-copilot", CancellationToken.None)).ShouldBe(1);
        _server.Requests.ShouldBeEmpty();
        _store.Saves.ShouldBe(0);
    }

    [Fact]
    public async Task Unconfigured_shorthand_is_its_own_github_instance_while_another_provider_owns_the_canonical_key()
    {
        _configuration.Set("github-copilot", "type", "openai");
        WriteAuth(new() { ["copilot"] = Entry(GitHub, host: null) });

        var auth = await Resolver().LoadAsync(Home, "copilot", CancellationToken.None);

        auth.ShouldNotBeNull().Authority.ShouldBe(CopilotAuthority.GitHub);
        auth.GitHubToken.ShouldBe(GitHub.GitHubToken);
    }

    [Fact]
    public async Task Canonical_instance_ignores_a_legacy_copilot_entry_owned_by_another_provider()
    {
        _configuration.Set("copilot", "type", "openai").Set("copilot", "host", Acme.Host);

        (await SavedHostAsync("github-copilot")).ShouldBeNull();
    }

    [Fact]
    public async Task Failed_relogin_leaves_existing_credentials_untouched()
    {
        WriteAuth(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = ReadAuth();
        _server.TokenExchangeStatus = HttpStatusCode.Forbidden;

        await Should.ThrowAsync<Exception>(() => LoginThroughWizardAsync("copilot-acme", CopilotAuthority.From(Contoso.Host)));

        ReadAuth().ShouldBe(before);
        _store.Saves.ShouldBe(0);
        _server.RequestsFor(Acme).ShouldBeEmpty();
    }

    [Fact]
    public async Task Relogin_to_a_different_host_runs_a_fresh_flow_and_never_reuses_the_old_tokens()
    {
        WriteAuth(new() { ["copilot-work"] = Entry(Acme, host: Acme.Host) });

        WriteConfig(("copilot-work", Acme.Host));

        await LoginThroughWizardAsync("copilot-work", CopilotAuthority.From(Contoso.Host));

        var entry = ReadAuth()["copilot-work"];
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

        ReadAuth()["github-copilot"].Host.ShouldBeNull();
        _server.ShouldNotCrossTenants();
        _server.Requests.Select(r => r.Uri.Host).Distinct().ShouldBe(["github.com", "api.github.com"], ignoreOrder: true);
    }

    [Fact]
    public async Task Login_refuses_an_instance_configured_for_another_provider()
    {
        _configuration.Set("copilot-acme", "type", "openai").Set("copilot-acme", "apiKey", "sk-openai");

        var session = await Setup().BeginAsync(new ProviderSetupRequest("copilot-acme", Home), CancellationToken.None);

        session.ShouldBeNull();
        _configuration.Get("copilot-acme", "type").ShouldBe("openai");
        _store.Saves.ShouldBe(0);
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Sign_in_is_staged_and_not_written_until_the_host_binding_is_saved()
    {
        WriteAuth(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = ReadAuth();
        var session = await Setup().ForHost(Contoso.Host)
            .BeginAsync(new ProviderSetupRequest("copilot-acme", Home), CancellationToken.None);

        var result = await session.ShouldNotBeNull().ConfigureAsync(CancellationToken.None);

        result.ShouldNotBeNull().AdditionalSettings.ShouldContain(s => s.Key == "host" && Equals(s.Value, Contoso.Host));
        ReadAuth().ShouldBe(before);
        _store.Saves.ShouldBe(0);
    }

    [Fact]
    public async Task Failed_config_write_does_not_commit_the_staged_sign_in()
    {
        WriteAuth(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = ReadAuth();
        WriteConfig(("copilot-acme", Acme.Host));

        var (exit, _) = await RunWizardAsync("copilot-acme", CopilotAuthority.From(Contoso.Host), rejectWrites: true);

        exit.ShouldNotBe(0);
        ReadAuth().ShouldBe(before);
        _store.Saves.ShouldBe(0);
        _configuration.Get("copilot-acme", "host").ShouldBe(Acme.Host);
        _server.Requests.ShouldContain(r => r.Uri.Host == Contoso.Host);
    }

    private async Task<string?> SavedHostAsync(string instance)
    {
        var configuration = await _configuration.ReadAsync(Home, CancellationToken.None);
        return CopilotProviderInstance.ReadHost(configuration, CopilotProviderInstance.FindProviderKey(configuration, instance));
    }

    private CopilotProviderSetup Setup(Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>>? login = null)
        => new(
            _store,
            _configuration,
            new ScriptedProviderCliDisplay(),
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

    // Drives the setup through the host's contract: the Copilot session stages the sign-in and
    // commits it only after the host has written the host binding. Returns the Copilot session it
    // exchanged.
    private async Task<OAuthCredentials> LoginThroughWizardAsync(
        string instance, CopilotAuthority authority, Func<string, string?, Task>? onAuth = null)
    {
        var (exit, exchanged) = await RunWizardAsync(instance, authority, onAuth);
        exit.ShouldBe(0);
        return exchanged.ShouldNotBeNull();
    }

    private async Task<(int Exit, OAuthCredentials? Exchanged)> RunWizardAsync(
        string instance, CopilotAuthority authority, Func<string, string?, Task>? onAuth = null, bool rejectWrites = false)
    {
        OAuthCredentials? exchanged = null;
        var setup = new CopilotProviderSetup(
            _store,
            _configuration,
            new ScriptedProviderCliDisplay(),
            authority.Value,
            async (signInAuthority, token) => await CopilotOAuth.LoginAsync(
                Http(), signInAuthority, null, static (_, _) => Task.CompletedTask, onAuth ?? (static (_, _) => Task.CompletedTask), null, token),
            async (credentials, token) => exchanged = await CopilotOAuth.RefreshAsync(Http(), credentials, token));
        var host = new ContractSetupLauncher(_configuration) { RejectWrites = rejectWrites };

        var exit = await host.RunAsync(new ProviderSetupLaunch(setup, instance, "github-copilot", Home, Verbose: false), CancellationToken.None);
        return (exit, exchanged);
    }

    private HttpClient Http() => new(_server, disposeHandler: false);

    private CopilotCliTransport Transport() => new(
        timeout => new HttpClient(_server, disposeHandler: false) { Timeout = timeout },
        (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct));

    private CopilotDiagnostics Diagnostics(CopilotCliTransport transport)
        => new(new ScriptedProviderCliDisplay(), _store, _configuration, transport);

    private CopilotCredentialResolver Resolver()
        => new(_store, _configuration, (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct));

    private static OAuthCredentialRecord Entry(FakeCopilotTenant tenant, string? host, bool expired = false) => new(
        "oauth",
        tenant.GitHubToken,
        tenant.CopilotToken,
        expired ? 1 : DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        tenant.ApiEndpoint,
        host);

    private void WriteAuth(Dictionary<string, OAuthCredentialRecord> entries)
    {
        foreach (var (entry, record) in entries)
            _store.Seed(entry, record);
    }

    private Dictionary<string, OAuthCredentialRecord> ReadAuth()
        => new(_store.Entries, StringComparer.OrdinalIgnoreCase);

    private void WriteConfig(params (string Instance, string? Host)[] providers)
    {
        foreach (var (instance, host) in providers)
        {
            _configuration
                .Set(instance, "type", "github-copilot")
                .Set(instance, "enabled", "true")
                .Set(instance, "apiKey", $"auth:{instance}")
                .Set(instance, "host", host);
        }
    }

    public void Dispose() => _server.Dispose();
}
