using System.Net;
using BotNexus.Agent.Providers.Copilot.Tests.Fakes;

namespace BotNexus.Agent.Providers.Copilot.Tests;

public sealed class CopilotOAuthAuthorityTests
{
    private static readonly FakeCopilotTenant GitHub = new("github.com", "gho_public", "cop_public", "https://api.individual.githubcopilot.com", "public-user");
    private static readonly FakeCopilotTenant Acme = new("acme.ghe.com", "gho_acme", "cop_acme", "https://copilot-api.acme.ghe.com", "acme-user");
    private static readonly FakeCopilotTenant Contoso = new("contoso.ghe.com", "gho_contoso", "cop_contoso", "https://eu.copilot-api.contoso.ghe.com", "contoso-user");

    private static Task NoDelay(TimeSpan delay, CancellationToken ct) => Task.CompletedTask;

    [Fact]
    public async Task LoginAsync_EnterpriseAuthority_IssuesPollsAndBindsOnTenantHost()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        using var client = new HttpClient(server);
        string? shownUri = null;

        var credentials = await CopilotOAuth.LoginAsync(
            client, CopilotAuthority.From("acme.ghe.com"), overrideBaseUrl: null, NoDelay,
            (uri, _) => { shownUri = uri; return Task.CompletedTask; }, onProgress: null, CancellationToken.None);

        shownUri.ShouldBe("https://acme.ghe.com/login/device");
        credentials.AccessToken.ShouldBe(Acme.GitHubToken);
        credentials.Authority.ShouldBe(CopilotAuthority.From("acme.ghe.com"));
        server.Requests.Select(r => r.Uri.AbsoluteUri).ShouldBe([
            "https://acme.ghe.com/login/device/code",
            "https://acme.ghe.com/login/oauth/access_token"]);
        server.ShouldNotCrossTenants();
    }

    [Fact]
    public async Task LoginAsync_GitHubDotCom_UsesLegacyEndpointsAndLeavesAuthorityUnset()
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme);
        using var client = new HttpClient(server);

        var credentials = await CopilotOAuth.LoginAsync(
            client, CopilotAuthority.GitHub, overrideBaseUrl: null, NoDelay,
            (_, _) => Task.CompletedTask, onProgress: null, CancellationToken.None);

        credentials.ShouldBe(new OAuthCredentials(GitHub.GitHubToken, "", 0));
        server.Requests.Select(r => r.Uri.AbsoluteUri).ShouldBe([
            "https://github.com/login/device/code",
            "https://github.com/login/oauth/access_token"]);
    }

    [Theory]
    [InlineData("https://github.com/login/device")]
    [InlineData("https://contoso.ghe.com/login/device")]
    [InlineData("http://acme.ghe.com/login/device")]
    [InlineData("https://acme.ghe.com.evil.net/login/device")]
    public async Task LoginAsync_EnterpriseForeignVerificationUri_FailsBeforePromptOrPolling(string verificationUri)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso) { VerificationUri = _ => verificationUri };
        using var client = new HttpClient(server);
        var prompted = false;

        var error = await Should.ThrowAsync<InvalidOperationException>(() => CopilotOAuth.LoginAsync(
            client, CopilotAuthority.From("acme.ghe.com"), overrideBaseUrl: null, NoDelay,
            (_, _) => { prompted = true; return Task.CompletedTask; }, onProgress: null, CancellationToken.None));

        prompted.ShouldBeFalse();
        error.Message.ShouldContain("acme.ghe.com");
        error.Message.ShouldNotContain("dc-acme.ghe.com");
        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public void ResolveOAuthEndpoints_EnterpriseWithLoopbackOverride_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => CopilotOAuth.ResolveOAuthEndpoints(CopilotAuthority.From("acme.ghe.com"), "http://127.0.0.1:5000"));

        error.Message.ShouldContain(CopilotOAuth.OAuthBaseUrlOverrideVariable);
    }

    [Fact]
    public void ResolveOAuthEndpoints_Enterprise_UsesTenantEndpoints()
        => CopilotOAuth.ResolveOAuthEndpoints(CopilotAuthority.From("acme.ghe.com"), null)
            .ShouldBe(("https://acme.ghe.com/login/device/code", "https://acme.ghe.com/login/oauth/access_token"));

    [Theory]
    [InlineData("acme.ghe.com", "https://copilot-api.acme.ghe.com")]
    [InlineData("contoso.ghe.com", "https://eu.copilot-api.contoso.ghe.com")]
    public async Task RefreshAsync_EnterpriseAuthority_ExchangesOnTenantApiHostAndKeepsAuthority(string host, string expectedEndpoint)
    {
        using var server = new FakeCopilotAuthorityServer(GitHub, Acme, Contoso);
        using var client = new HttpClient(server);
        var tenant = host == Acme.Host ? Acme : Contoso;
        var authority = CopilotAuthority.From(host);

        var refreshed = await CopilotOAuth.RefreshAsync(
            client, new OAuthCredentials(tenant.GitHubToken, tenant.GitHubToken, 0, null, authority), CancellationToken.None);

        refreshed.AccessToken.ShouldBe(tenant.CopilotToken);
        refreshed.RefreshToken.ShouldBe(tenant.GitHubToken);
        refreshed.ApiEndpoint.ShouldBe(expectedEndpoint);
        refreshed.Authority.ShouldBe(authority);
        server.Requests.ShouldHaveSingleItem().Uri.AbsoluteUri.ShouldBe($"https://api.{host}/copilot_internal/v2/token");
        server.ShouldNotCrossTenants();
    }

    [Fact]
    public async Task RefreshAsync_EnterpriseWithoutAdvertisedEndpoint_UsesTenantDefaultNotPublicHost()
    {
        var tenant = Acme with { ApiEndpoint = null };
        using var server = new FakeCopilotAuthorityServer(tenant);
        using var client = new HttpClient(server);

        var refreshed = await CopilotOAuth.RefreshAsync(
            client, new OAuthCredentials(tenant.GitHubToken, tenant.GitHubToken, 0, null, CopilotAuthority.From(tenant.Host)), CancellationToken.None);

        refreshed.ApiEndpoint.ShouldBe("https://copilot-api.acme.ghe.com");
    }

    [Theory]
    [InlineData("https://api.individual.githubcopilot.com")]
    [InlineData("https://copilot-api.contoso.ghe.com")]
    [InlineData("http://copilot-api.acme.ghe.com")]
    [InlineData("https://user:pw@copilot-api.acme.ghe.com")]
    [InlineData("https://copilot-api.acme.ghe.com.evil.net")]
    public async Task RefreshAsync_EnterpriseUntrustedAdvertisedEndpoint_FailsWithoutPublicFallback(string advertised)
    {
        var tenant = Acme with { ApiEndpoint = advertised };
        using var server = new FakeCopilotAuthorityServer(tenant);
        using var client = new HttpClient(server);

        var error = await Should.ThrowAsync<CopilotEndpointValidationException>(() => CopilotOAuth.RefreshAsync(
            client, new OAuthCredentials(tenant.GitHubToken, tenant.GitHubToken, 0, null, CopilotAuthority.From(tenant.Host)), CancellationToken.None));

        error.Message.ShouldNotContain(tenant.CopilotToken);
        error.Message.ShouldNotContain(tenant.GitHubToken);
    }

    [Fact]
    public async Task RefreshAsync_GitHubDotComRejectedAdvertisedEndpoint_KeepsNullFallback()
    {
        var tenant = GitHub with { ApiEndpoint = "https://evil.example.com" };
        using var server = new FakeCopilotAuthorityServer(tenant);
        using var client = new HttpClient(server);

        var refreshed = await CopilotOAuth.RefreshAsync(
            client, new OAuthCredentials(tenant.GitHubToken, tenant.GitHubToken, 0), CancellationToken.None);

        refreshed.ApiEndpoint.ShouldBeNull();
        refreshed.Authority.ShouldBeNull();
        server.Requests.ShouldHaveSingleItem().Uri.AbsoluteUri.ShouldBe("https://api.github.com/copilot_internal/v2/token");
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.Found)]
    public async Task RefreshAsync_RedirectResponse_IsAFailureNotFollowed(HttpStatusCode status)
    {
        using var server = new FakeCopilotAuthorityServer(Acme) { TokenExchangeStatus = status };
        using var client = new HttpClient(server);

        await Should.ThrowAsync<HttpRequestException>(() => CopilotOAuth.RefreshAsync(
            client, new OAuthCredentials(Acme.GitHubToken, Acme.GitHubToken, 0, null, CopilotAuthority.From(Acme.Host)), CancellationToken.None));

        server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public void SharedClientHandler_DoesNotFollowRedirects()
        => CopilotOAuth.CreateNoRedirectHandler().AllowAutoRedirect.ShouldBeFalse();
}
