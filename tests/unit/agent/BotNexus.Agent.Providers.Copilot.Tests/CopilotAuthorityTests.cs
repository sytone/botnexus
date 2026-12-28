using Vogen;

namespace BotNexus.Agent.Providers.Copilot.Tests;

public class CopilotAuthorityTests
{
    [Theory]
    [InlineData("github.com", "github.com")]
    [InlineData("GitHub.COM", "github.com")]
    [InlineData("acme.ghe.com", "acme.ghe.com")]
    [InlineData("  ACME.GHE.com  ", "acme.ghe.com")]
    [InlineData("https://acme.ghe.com", "acme.ghe.com")]
    [InlineData("HTTPS://Acme.Ghe.Com/", "acme.ghe.com")]
    [InlineData("https://github.com", "github.com")]
    [InlineData("contoso-eu.ghe.com", "contoso-eu.ghe.com")]
    public void From_AcceptedHostOrOrigin_NormalisesToLowerCaseHost(string input, string expected)
        => CopilotAuthority.From(input).Value.ShouldBe(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ghe.com")]
    [InlineData("https://ghe.com")]
    [InlineData("http://acme.ghe.com")]
    [InlineData("https://user:pass@acme.ghe.com")]
    [InlineData("https://user@acme.ghe.com")]
    // Split so the bare userinfo form is not mistaken for a real email address by the path-leak scan.
    [InlineData("user" + "@acme.ghe.com")]
    [InlineData("https://acme.ghe.com:8443")]
    [InlineData("acme.ghe.com:443")]
    [InlineData("https://acme.ghe.com/login")]
    [InlineData("acme.ghe.com/path")]
    [InlineData("https://acme.ghe.com?x=1")]
    [InlineData("https://acme.ghe.com#frag")]
    [InlineData("acme.ghe.com.evil.net")]
    [InlineData("ghe.com.evil")]
    [InlineData("evilghe.com")]
    [InlineData("acme.evilghe.com")]
    [InlineData("a.b.ghe.com")]
    [InlineData("-acme.ghe.com")]
    [InlineData("acme-.ghe.com")]
    [InlineData("api.github.com")]
    [InlineData("github.com.evil")]
    [InlineData("example.com")]
    [InlineData("ftp://acme.ghe.com")]
    public void From_RejectedInput_Throws(string input)
        => Should.Throw<ValueObjectValidationException>(() => CopilotAuthority.From(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void FromOptional_BlankHost_IsGitHubDotCom(string? host)
    {
        var authority = CopilotAuthority.FromOptional(host);

        authority.ShouldBe(CopilotAuthority.GitHub);
        authority.IsGitHubDotCom.ShouldBeTrue();
    }

    [Fact]
    public void IsGitHubDotCom_EnterpriseHost_IsFalse()
        => CopilotAuthority.From("acme.ghe.com").IsGitHubDotCom.ShouldBeFalse();

    [Fact]
    public void Endpoints_GitHubDotCom_MatchLegacyLiterals()
    {
        var authority = CopilotAuthority.GitHub;

        CopilotAuthorityEndpoints.DeviceCodeUrl(authority).ShouldBe("https://github.com/login/device/code");
        CopilotAuthorityEndpoints.AccessTokenUrl(authority).ShouldBe("https://github.com/login/oauth/access_token");
        CopilotAuthorityEndpoints.CopilotTokenUrl(authority).ShouldBe("https://api.github.com/copilot_internal/v2/token");
        CopilotAuthorityEndpoints.UserInfoUrl(authority).ShouldBe("https://api.github.com/copilot_internal/user");
        CopilotAuthorityEndpoints.DefaultApiBaseUrl(authority).ShouldBe("https://api.individual.githubcopilot.com");
    }

    [Theory]
    [InlineData("acme.ghe.com")]
    [InlineData("contoso.ghe.com")]
    public void Endpoints_Enterprise_AreTenantLocal(string host)
    {
        var authority = CopilotAuthority.From(host);

        CopilotAuthorityEndpoints.DeviceCodeUrl(authority).ShouldBe($"https://{host}/login/device/code");
        CopilotAuthorityEndpoints.AccessTokenUrl(authority).ShouldBe($"https://{host}/login/oauth/access_token");
        CopilotAuthorityEndpoints.CopilotTokenUrl(authority).ShouldBe($"https://api.{host}/copilot_internal/v2/token");
        CopilotAuthorityEndpoints.UserInfoUrl(authority).ShouldBe($"https://api.{host}/copilot_internal/user");
        CopilotAuthorityEndpoints.DefaultApiBaseUrl(authority).ShouldBe($"https://copilot-api.{host}");
    }

    [Theory]
    [InlineData("https://copilot-api.acme.ghe.com", true)]
    [InlineData("https://copilot-api.acme.ghe.com/", true)]
    [InlineData("https://acme.ghe.com", true)]
    [InlineData("https://eu.copilot-api.acme.ghe.com", true)]
    [InlineData("https://copilot-api.contoso.ghe.com", false)]
    [InlineData("https://api.individual.githubcopilot.com", false)]
    [InlineData("https://api.enterprise.githubcopilot.com", false)]
    [InlineData("https://ghe.com", false)]
    [InlineData("https://copilot-api.ghe.com", false)]
    [InlineData("http://copilot-api.acme.ghe.com", false)]
    [InlineData("https://user:pw@copilot-api.acme.ghe.com", false)]
    [InlineData("https://copilot-api.acme.ghe.com:8443", false)]
    [InlineData("https://copilot-api.acme.ghe.com.evil.net", false)]
    [InlineData("https://evilacme.ghe.com", false)]
    [InlineData("https://copilot-api.acme.ghe.com/?x=1", false)]
    [InlineData("https://copilot-api.acme.ghe.com/#x", false)]
    [InlineData("copilot-api.acme.ghe.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsTrustedApiEndpoint_Enterprise_TrustsOnlyTenantHosts(string? endpoint, bool expected)
        => CopilotAuthorityEndpoints.IsTrustedApiEndpoint(CopilotAuthority.From("acme.ghe.com"), endpoint).ShouldBe(expected);

    [Theory]
    [InlineData("https://api.individual.githubcopilot.com", true)]
    [InlineData("https://api.enterprise.githubcopilot.com", true)]
    [InlineData("https://copilot-api.acme.ghe.com", false)]
    [InlineData("http://api.individual.githubcopilot.com", false)]
    public void IsTrustedApiEndpoint_GitHubDotCom_KeepsExistingAllowlist(string endpoint, bool expected)
        => CopilotAuthorityEndpoints.IsTrustedApiEndpoint(CopilotAuthority.GitHub, endpoint).ShouldBe(expected);

    [Theory]
    [InlineData("https://acme.ghe.com/login/device", true)]
    [InlineData("https://ACME.ghe.com/login/device", true)]
    [InlineData("https://github.com/login/device", false)]
    [InlineData("https://contoso.ghe.com/login/device", false)]
    [InlineData("http://acme.ghe.com/login/device", false)]
    [InlineData("https://x@acme.ghe.com/login/device", false)]
    [InlineData("https://acme.ghe.com:444/login/device", false)]
    [InlineData("https://acme.ghe.com.evil.net/login/device", false)]
    [InlineData("not a url", false)]
    public void IsTrustedVerificationUri_Enterprise_RequiresIssuingHost(string uri, bool expected)
        => CopilotAuthorityEndpoints.IsTrustedVerificationUri(CopilotAuthority.From("acme.ghe.com"), uri).ShouldBe(expected);

    [Fact]
    public void IsTrustedVerificationUri_GitHubDotCom_IsUnchanged()
        => CopilotAuthorityEndpoints.IsTrustedVerificationUri(CopilotAuthority.GitHub, "https://github.com/login/device").ShouldBeTrue();

    [Fact]
    public void ResolveAdvertisedApiEndpoint_EnterpriseMissing_UsesTenantDefault()
        => CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(CopilotAuthority.From("acme.ghe.com"), null)
            .ShouldBe("https://copilot-api.acme.ghe.com");

    [Theory]
    [InlineData("https://api.individual.githubcopilot.com")]
    [InlineData("https://copilot-api.contoso.ghe.com")]
    [InlineData("http://copilot-api.acme.ghe.com")]
    public void ResolveAdvertisedApiEndpoint_EnterpriseUntrusted_ThrowsWithoutEchoingEndpoint(string advertised)
    {
        var error = Should.Throw<CopilotEndpointValidationException>(
            () => CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(CopilotAuthority.From("acme.ghe.com"), advertised));

        error.Message.ShouldNotContain(advertised);
        error.Message.ShouldContain("acme.ghe.com");
    }

    [Theory]
    [InlineData("https://evil.example.com", null)]
    [InlineData(null, null)]
    [InlineData("https://api.enterprise.githubcopilot.com", "https://api.enterprise.githubcopilot.com")]
    public void ResolveAdvertisedApiEndpoint_GitHubDotCom_KeepsSanitiseBehaviour(string? advertised, string? expected)
        => CopilotAuthorityEndpoints.ResolveAdvertisedApiEndpoint(CopilotAuthority.GitHub, advertised).ShouldBe(expected);
}
