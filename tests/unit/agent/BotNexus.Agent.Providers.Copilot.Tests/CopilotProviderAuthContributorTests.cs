using BotNexus.Agent.Providers.Copilot;
using BotNexus.Agent.Providers.Copilot.Headers;
using BotNexus.Agent.Providers.Core.AccountUsage;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core.Registry;
using Shouldly;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// The Copilot package owns every Copilot authentication rule the gateway applies: which instances it
/// claims, which keys alias each other, how a stored credential binds to the instance's GitHub
/// authority and what a call is attributed to. These tests pin those rules at the contract, so the
/// gateway can stay ignorant of them.
/// </summary>
public sealed class CopilotProviderAuthContributorTests
{
    private const long FarFutureUnixMs = 4_102_444_800_000;

    private readonly CopilotProviderAuthContributor _contributor = new();

    [Theory]
    [InlineData("github-copilot", null)]
    [InlineData("copilot", null)]
    [InlineData("work", "github-copilot")]
    [InlineData("work", "COPILOT")]
    public void GetPolicy_ClaimsCopilotInstances(string key, string? type)
        => _contributor.GetPolicy(Instance(key, type)).ShouldNotBeNull();

    [Theory]
    [InlineData("openai", null)]
    [InlineData("work", "openai")]
    [InlineData("github-copilot", "openai")]
    public void GetPolicy_LeavesOtherProvidersUnclaimed(string key, string? type)
        => _contributor.GetPolicy(Instance(key, type)).ShouldBeNull();

    [Theory]
    [InlineData("github-copilot", "copilot")]
    [InlineData("COPILOT", "github-copilot")]
    public void GetEquivalentInstanceKeys_PairsOnlyTheCanonicalAliases(string key, string equivalent)
        => _contributor.GetEquivalentInstanceKeys(key).ShouldContain(k => string.Equals(k, equivalent, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void GetEquivalentInstanceKeys_NamedInstanceHasNoAlias()
        => _contributor.GetEquivalentInstanceKeys("work").ShouldBeEmpty();

    [Fact]
    public void BindExecution_UnboundEvidence_DeclaresAttributionUnavailable()
    {
        var binding = Policy("work", null).BindExecution(ProviderExecutionEvidence.Unbound);

        binding.Metadata[CopilotHeaderScope.MetadataKey].ShouldBe(CopilotHeaderAttribution.Unavailable);
        binding.WithholdCredential.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("github.com", null, true)]
    [InlineData("acme.ghe.com", "acme.ghe.com", true)]
    [InlineData("acme.ghe.com", null, false)]
    [InlineData(null, "acme.ghe.com", false)]
    [InlineData("acme.ghe.com", "contoso.ghe.com", false)]
    public void Bind_AcceptsOnlyACredentialFromTheConfiguredAuthority(string? configuredHost, string? credentialHost, bool accepted)
    {
        var rejection = Policy("work", configuredHost).Bind(Credential(credentialHost));

        if (accepted)
        {
            rejection.ShouldBeNull();
            return;
        }

        rejection.ShouldNotBeNull();
        rejection.FailureClass.ShouldBe("CopilotAuthorityMismatch");
        rejection.Remedy.ShouldBe("botnexus provider copilot login --instance work");
        rejection.Message.ShouldNotContain("acme");
        rejection.Message.ShouldNotContain("contoso");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("github.com", true)]
    [InlineData("acme.ghe.com", false)]
    [InlineData("acme.ghe.com.evil", false)]
    public void AmbientCredentials_AreOnlyAdmittedForGitHubDotCom(string? configuredHost, bool ambient)
    {
        var policy = Policy("work", configuredHost);

        policy.AllowsAmbientCredentials.ShouldBe(ambient);
    }

    [Fact]
    public void ResolveApiEndpoint_GheInstanceDefaultsInsideItsTenant()
        => Policy("work", "acme.ghe.com").ResolveApiEndpoint(Credential("acme.ghe.com", endpoint: null))
            .ShouldBe(CopilotAuthorityEndpoints.DefaultApiBaseUrl(CopilotAuthority.From("acme.ghe.com")));

    [Theory]
    [InlineData("https://api.githubcopilot.com")]
    [InlineData("https://copilot-api.contoso.ghe.com")]
    public void ResolveApiEndpoint_GheInstanceRefusesAnEndpointOutsideItsTenant(string endpoint)
        => Policy("work", "acme.ghe.com").ResolveApiEndpoint(Credential("acme.ghe.com", endpoint)).ShouldBeNull();

    [Fact]
    public void ResolveApiEndpoint_MismatchedCredentialYieldsNoEndpoint()
        => Policy("work", "acme.ghe.com").ResolveApiEndpoint(Credential(null)).ShouldBeNull();

    [Fact]
    public void ResolveApiEndpoint_GitHubDotComPrefersTheStoredEndpoint()
        => Policy("work", null, baseUrl: "https://configured.test")
            .ResolveApiEndpoint(Credential(null, "https://api.individual.githubcopilot.com"))
            .ShouldBe("https://api.individual.githubcopilot.com");

    [Fact]
    public void BindAccount_ScopesANamedInstanceToItselfAndItsIssuer()
    {
        var scope = Policy("WORK", "acme.ghe.com")
            .BindAccount(new ProviderAccountEvidence(Credential("acme.ghe.com", "https://copilot-api.acme.ghe.com"), [], []));

        scope.ShouldNotBeNull();
        scope.Scope.ShouldBe("work");
        scope.IssuerHost.ShouldBe("acme.ghe.com");
    }

    [Fact]
    public void BindAccount_CanonicalAliasesShareTheCanonicalScope()
    {
        var scope = Policy("copilot", null)
            .BindAccount(new ProviderAccountEvidence(Credential(null), [], [CopilotProviderInstances.Canonical]));

        scope.ShouldNotBeNull();
        scope.Scope.ShouldBe(CopilotProviderInstances.Canonical);
        scope.IssuerHost.ShouldBeNull();
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("github-copilot")]
    public void BindAccount_CanonicalKeyWhosePartnerIsNoLongerAnAlias_IsScopedToItself(string key)
    {
        var scope = Policy(key, null)
            .BindAccount(new ProviderAccountEvidence(Credential(null), [Credential(null) with { Refresh = "other" }], []));

        scope.ShouldNotBeNull();
        scope.Scope.ShouldBe(key);
    }

    [Fact]
    public void BindAccount_CanonicalWithADistinctAliasSignInIsNotAttributed()
        => Policy("github-copilot", null)
            .BindAccount(new ProviderAccountEvidence(Credential(null), [Credential(null) with { Refresh = "other" }], [CopilotProviderInstances.LegacyAlias]))
            .ShouldBeNull();

    [Fact]
    public void BindAccount_NonOAuthCredentialIsNotAttributed()
        => Policy("work", null)
            .BindAccount(new ProviderAccountEvidence(Credential(null) with { Type = "token" }, [], []))
            .ShouldBeNull();

    [Fact]
    public void BindExecution_BindsTheIssuerAuthorityAndAccountScope()
    {
        var account = new ProviderAccountCredential(CopilotProviderInstances.Canonical, "work", "generation-1", "gho_token", "acme.ghe.com");

        var binding = Policy("work", "acme.ghe.com")
            .BindExecution(new ProviderExecutionEvidence(false, Credential("acme.ghe.com"), account));

        binding.WithholdCredential.ShouldBeFalse();
        binding.Metadata[CopilotExecutionAuthority.MetadataKey].ShouldBe(CopilotAuthority.From("acme.ghe.com"));
        var scope = binding.Metadata[CopilotHeaderScope.MetadataKey].ShouldBeOfType<CopilotHeaderScope>();
        scope.Instance.ShouldBe("work");
        scope.Generation.ShouldBe("generation-1");
    }

    [Fact]
    public void BindExecution_RejectedCredentialWithholdsTheKeyAndBindsNoAuthority()
    {
        var binding = Policy("work", "acme.ghe.com")
            .BindExecution(new ProviderExecutionEvidence(true, Credential("acme.ghe.com"), null));

        binding.WithholdCredential.ShouldBeTrue();
        binding.Metadata.ShouldNotContainKey(CopilotExecutionAuthority.MetadataKey);
        binding.Metadata[CopilotHeaderScope.MetadataKey].ShouldBe(CopilotHeaderAttribution.Unavailable);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("acme.ghe.com", true)]
    [InlineData("https://ACME.ghe.com", true)]
    [InlineData("acme.ghe.com.evil", false)]
    [InlineData("https://acme.ghe.com:8443", false)]
    public void ValidateConfiguration_RefusesAMalformedAuthority(string? host, bool valid)
    {
        var errors = Policy("work", host).ValidateConfiguration("providers.work");

        if (valid)
            errors.ShouldBeEmpty();
        else
            errors.ShouldHaveSingleItem().ShouldStartWith("providers.work.host ");
    }

    [Theory]
    [InlineData("oauth", FarFutureUnixMs, "https://api.githubcopilot.com", false)]
    [InlineData("oauth", 1L, "https://api.githubcopilot.com", true)]
    [InlineData("oauth", FarFutureUnixMs, null, true)]
    [InlineData("token", FarFutureUnixMs, null, false)]
    [InlineData("token", 1L, "https://api.githubcopilot.com", false)]
    public void NeedsRefresh_OAuthNearExpiryOrWithoutAnAdvertisedEndpoint(string type, long expires, string? endpoint, bool expected)
        => Policy("work", null)
            .NeedsRefresh(new StoredProviderCredential(type, "gho_token", "cop_token", expires, endpoint, null), DateTimeOffset.UtcNow)
            .ShouldBe(expected);

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "https://api.githubcopilot.com/")]
    [InlineData("copilot-exchanged", null)]
    public void DescribeExecution_RoutesToTheAdvertisedEndpointUnderTheExchangedMode(string? mode, string? baseUrl)
    {
        var route = PolicyWith(mode, baseUrl).DescribeExecution(Credential(null)).ShouldNotBeNull();

        route.Endpoint.TrimEnd('/').ShouldBe("https://api.githubcopilot.com");
        route.AuthenticationMode.ShouldBe("copilot-exchanged");
    }

    [Theory]
    [InlineData("token", null, "https://api.githubcopilot.com")]
    [InlineData(null, "https://copilot-api.acme.ghe.com", "https://api.githubcopilot.com")]
    [InlineData(null, "not a url", "https://api.githubcopilot.com")]
    [InlineData(null, null, "https://api.githubcopilot.com/?x=1")]
    [InlineData(null, null, "https://api.githubcopilot.com/#frag")]
    [InlineData(null, null, "relative/path")]
    [InlineData(null, null, null)]
    public void DescribeExecution_RefusesAnUnattributableRoute(string? mode, string? baseUrl, string? endpoint)
        => PolicyWith(mode, baseUrl).DescribeExecution(Credential(null, endpoint)).ShouldBeNull();

    private IProviderAuthPolicy PolicyWith(string? authenticationMode, string? baseUrl)
        => _contributor.GetPolicy(new ProviderAuthInstance("work",
            new ConfiguredProviderInstance("work", "github-copilot", Enabled: true, Host: null, baseUrl) { AuthenticationMode = authenticationMode }))
            .ShouldNotBeNull();

    [Fact]
    public async Task RefreshAsync_ExchangesOnTheCredentialsOwnAuthorityAndKeepsItsHost()
    {
        OAuthCredentials? presented = null;
        var contributor = new CopilotProviderAuthContributor(new CopilotCredentialRefresher((credentials, _) =>
        {
            presented = credentials;
            return Task.FromResult(new OAuthCredentials("fresh-access", "fresh-refresh", 2_000_000_000, null, credentials.Authority));
        }));
        var policy = contributor.GetPolicy(Instance("work", "github-copilot", "acme.ghe.com")).ShouldNotBeNull();
        var stored = Credential("acme.ghe.com", "https://copilot-api.acme.ghe.com");

        var refreshed = await policy.RefreshAsync(stored, CancellationToken.None);

        presented.ShouldNotBeNull();
        presented.RefreshToken.ShouldBe("gho_token");
        presented.ExpiresAt.ShouldBe(FarFutureUnixMs / 1000);
        presented.Authority.ShouldBe(CopilotAuthority.From("acme.ghe.com"));
        refreshed.Access.ShouldBe("fresh-access");
        refreshed.Refresh.ShouldBe("fresh-refresh");
        refreshed.ExpiresAtUnixMs.ShouldBe(2_000_000_000_000);
        refreshed.Endpoint.ShouldBe("https://copilot-api.acme.ghe.com");
        refreshed.Host.ShouldBe("acme.ghe.com");
    }

    [Fact]
    public async Task RefreshAsync_GitHubDotComCredentialPresentsNoExplicitAuthority()
    {
        OAuthCredentials? presented = null;
        var refresher = new CopilotCredentialRefresher((credentials, _) =>
        {
            presented = credentials;
            return Task.FromResult(credentials with { AccessToken = "fresh", ApiEndpoint = "https://api.individual.githubcopilot.com" });
        });

        var refreshed = await refresher.RefreshAsync(Credential(null), CancellationToken.None);

        presented.ShouldNotBeNull();
        presented.Authority.ShouldBeNull();
        refreshed.Endpoint.ShouldBe("https://api.individual.githubcopilot.com");
        refreshed.Host.ShouldBeNull();
    }

    private IProviderAuthPolicy Policy(string key, string? host, string? baseUrl = null)
        => _contributor.GetPolicy(Instance(key, "github-copilot", host, baseUrl)).ShouldNotBeNull();

    private static ProviderAuthInstance Instance(string key, string? type, string? host = null, string? baseUrl = null)
        => new(key, type is null ? null : new ConfiguredProviderInstance(key, type, Enabled: true, host, baseUrl));

    private static StoredProviderCredential Credential(string? host, string? endpoint = "https://api.githubcopilot.com")
        => new(StoredProviderCredential.OAuthType, "gho_token", "cop_token", FarFutureUnixMs, endpoint, host);
}
