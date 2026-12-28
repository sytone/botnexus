using System.CommandLine;
using System.Net;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;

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
        string? capturedHost = "unset";
        Func<string, string, bool, string, string?, CancellationToken, Task<int>> alias = (_, _, _, _, host, _) =>
        {
            capturedHost = host;
            return Task.FromResult(0);
        };
        var root = new RootCommand();
        root.AddCommand(CopilotProviderSubcommand.Build(new Option<bool>("--verbose"), new Option<string?>("--target"), alias));

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme", "--host", "acme.ghe.com"])).ShouldBe(0);
        capturedHost.ShouldBe("acme.ghe.com");

        (await root.InvokeAsync(["copilot", "login", "--instance", "copilot-acme"])).ShouldBe(0);
        capturedHost.ShouldBeNull();
    }

    [Fact]
    public void Login_authority_prefers_explicit_host_then_saved_host_then_github()
    {
        var config = ConfigWith("copilot-acme", "acme.ghe.com");

        ProviderCommand.ResolveCopilotLoginAuthority(config, "copilot-acme", "HTTPS://Contoso.GHE.com", out _)
            .ShouldBe(CopilotAuthority.From("contoso.ghe.com"));
        ProviderCommand.ResolveCopilotLoginAuthority(config, "COPILOT-ACME", null, out _)
            .ShouldBe(CopilotAuthority.From("acme.ghe.com"));
        ProviderCommand.ResolveCopilotLoginAuthority(config, "copilot-new", null, out _)
            .ShouldBe(CopilotAuthority.GitHub);
    }

    [Theory]
    [InlineData("ghe.com")]
    [InlineData("acme.ghe.com.evil")]
    [InlineData("http://acme.ghe.com")]
    [InlineData("https://acme.ghe.com/path")]
    [InlineData("https://user@acme.ghe.com")]
    [InlineData("acme.ghe.com:8443")]
    public void Login_authority_rejects_invalid_explicit_or_saved_host(string host)
    {
        ProviderCommand.ResolveCopilotLoginAuthority(new PlatformConfig(), "copilot-acme", host, out var explicitError).ShouldBeNull();
        explicitError.ShouldNotBeNull().ShouldContain("--host");

        ProviderCommand.ResolveCopilotLoginAuthority(ConfigWith("copilot-acme", host), "copilot-acme", null, out var savedError).ShouldBeNull();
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

        var saved = await ProviderCommand.LoginAndSaveAsync(
            "copilot-acme",
            _home,
            async ct => await CopilotOAuth.LoginAsync(
                Http(), CopilotAuthority.From(Acme.Host), null, static (_, _) => Task.CompletedTask,
                (uri, _) => { verificationUri = uri; return Task.CompletedTask; }, null, ct),
            (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct),
            CancellationToken.None);

        saved.ShouldNotBeNull().Authority.ShouldBe(CopilotAuthority.From(Acme.Host));
        new Uri(verificationUri.ShouldNotBeNull()).Host.ShouldBe(Acme.Host);
        var entries = await ReadAuthAsync();
        entries["copilot-acme"].Host.ShouldBe(Acme.Host);
        entries["copilot-acme"].Access.ShouldBe(Acme.CopilotToken);
        entries["copilot-acme"].Endpoint.ShouldBe(Acme.ApiEndpoint);
        entries["github-copilot"].ShouldBeEquivalentTo(originalOthers["github-copilot"]);
        entries["copilot-contoso"].ShouldBeEquivalentTo(originalOthers["copilot-contoso"]);

        await WriteConfigAsync(("copilot-acme", Acme.Host), ("copilot-contoso", Contoso.Host));
        var transport = Transport();
        (await CopilotProviderSubcommand.ExecuteWhoamiAsync(_home, "copilot-acme", transport, CancellationToken.None)).ShouldBe(0);
        (await CopilotProviderSubcommand.ExecuteQuotaAsync(_home, "copilot-acme", transport, CancellationToken.None)).ShouldBe(0);
        (await CopilotProviderSubcommand.ExecuteModelsAsync(_home, "copilot-acme", transport, CancellationToken.None)).ShouldBe(0);
        (await CopilotProviderSubcommand.ExecuteTestAsync(_home, "copilot-acme", null, "ping", transport, CancellationToken.None)).ShouldBe(0);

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

        var auth = await CopilotAuthLoader.LoadAsync(_home, "copilot-contoso", Transport().Refresh, CancellationToken.None);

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

        var auth = await CopilotAuthLoader.LoadAsync(_home, "copilot", Transport().Refresh, CancellationToken.None);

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
            () => CopilotAuthLoader.LoadAsync(_home, "copilot-work", Transport().Refresh, CancellationToken.None));

        ex.Message.ShouldContain("provider copilot login --instance copilot-work");
        ex.Message.ShouldNotContain(Acme.GitHubToken);
        ex.Message.ShouldNotContain(Acme.CopilotToken);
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
            () => CopilotAuthLoader.LoadAsync(_home, "copilot-acme", Transport().Refresh, CancellationToken.None));

        await Should.ThrowAsync<CopilotEndpointValidationException>(
            () => CopilotProviderSubcommand.ExecuteModelsAsync(_home, "copilot-acme", Transport(), CancellationToken.None));
        _server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Failed_relogin_leaves_existing_credentials_untouched()
    {
        await WriteAuthAsync(new() { ["copilot-acme"] = Entry(Acme, host: Acme.Host) });
        var before = await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"));
        _server.TokenExchangeStatus = HttpStatusCode.Forbidden;

        await Should.ThrowAsync<Exception>(() => ProviderCommand.LoginAndSaveAsync(
            "copilot-acme",
            _home,
            async ct => await CopilotOAuth.LoginAsync(
                Http(), CopilotAuthority.From(Contoso.Host), null, static (_, _) => Task.CompletedTask,
                static (_, _) => Task.CompletedTask, null, ct),
            (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct),
            CancellationToken.None));

        (await File.ReadAllBytesAsync(Path.Combine(_home, "auth.json"))).ShouldBe(before);
        _server.RequestsFor(Acme).ShouldBeEmpty();
    }

    [Fact]
    public async Task Relogin_to_a_different_host_runs_a_fresh_flow_and_never_reuses_the_old_tokens()
    {
        await WriteAuthAsync(new() { ["copilot-work"] = Entry(Acme, host: Acme.Host) });

        await ProviderCommand.LoginAndSaveAsync(
            "copilot-work",
            _home,
            async ct => await CopilotOAuth.LoginAsync(
                Http(), CopilotAuthority.From(Contoso.Host), null, static (_, _) => Task.CompletedTask,
                static (_, _) => Task.CompletedTask, null, ct),
            (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct),
            CancellationToken.None);

        var entry = (await ReadAuthAsync())["copilot-work"];
        entry.Host.ShouldBe(Contoso.Host);
        entry.Refresh.ShouldBe(Contoso.GitHubToken);
        entry.Access.ShouldBe(Contoso.CopilotToken);
        _server.ShouldNotCrossTenants();
        _server.RequestsFor(Acme).ShouldBeEmpty();
        _server.Requests.ShouldContain(r => r.Uri.ToString() == $"https://{Contoso.Host}/login/device/code");
    }

    [Fact]
    public async Task GitHub_login_writes_no_host_so_legacy_shape_is_unchanged()
    {
        await ProviderCommand.LoginAndSaveAsync(
            "github-copilot",
            _home,
            async ct => await CopilotOAuth.LoginAsync(
                Http(), CopilotAuthority.GitHub, null, static (_, _) => Task.CompletedTask,
                static (_, _) => Task.CompletedTask, null, ct),
            (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct),
            CancellationToken.None);

        var raw = await File.ReadAllTextAsync(Path.Combine(_home, "auth.json"));
        raw.ShouldNotContain("\"host\"");
        _server.ShouldNotCrossTenants();
        _server.Requests.Select(r => r.Uri.Host).Distinct().ShouldBe(["github.com", "api.github.com"], ignoreOrder: true);
    }

    private HttpClient Http() => new(_server, disposeHandler: false);

    private CopilotCliTransport Transport() => new(
        timeout => new HttpClient(_server, disposeHandler: false) { Timeout = timeout },
        (credentials, ct) => CopilotOAuth.RefreshAsync(Http(), credentials, ct));

    private static PlatformConfig ConfigWith(string instance, string host) => new()
    {
        Providers = new(StringComparer.OrdinalIgnoreCase)
        {
            [instance] = new ProviderConfig { Type = "github-copilot", Host = host }
        }
    };

    private static ProviderCommand.AuthFileEntry Entry(FakeCopilotTenant tenant, string? host, bool expired = false) => new()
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

    private Task WriteAuthAsync(Dictionary<string, ProviderCommand.AuthFileEntry> entries)
        => File.WriteAllTextAsync(Path.Combine(_home, "auth.json"), JsonSerializer.Serialize(entries, AuthJson));

    private async Task<Dictionary<string, ProviderCommand.AuthFileEntry>> ReadAuthAsync()
        => JsonSerializer.Deserialize<Dictionary<string, ProviderCommand.AuthFileEntry>>(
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
        if (Directory.Exists(_home))
            Directory.Delete(_home, recursive: true);
    }
}
