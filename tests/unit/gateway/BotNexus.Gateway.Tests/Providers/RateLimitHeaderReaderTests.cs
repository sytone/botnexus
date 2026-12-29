using System.Net;
using BotNexus.Agent.Providers.Core.RateLimits;
using BotNexus.Gateway.Providers;
using BotNexus.Gateway.Tests.Helpers;

namespace BotNexus.Gateway.Tests.Providers;

public sealed class RateLimitHeaderReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 25, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Parse_VendorAndConventionalHeaders_PrefersVendorDialect()
    {
        using var response = Response(
            ("anthropic-ratelimit-requests-limit", "200"),
            ("x-ratelimit-limit-requests", "999"),
            ("anthropic-ratelimit-tokens-remaining", "50"),
            ("x-ratelimit-remaining-tokens", "75"));

        var snapshot = ShippedProviderContracts.RateLimitHeaders.Parse("anthropic", response, Now);

        snapshot.RequestsLimit.ShouldBe(200);
        snapshot.TokensRemaining.ShouldBe(50);
    }

    [Fact]
    public void Parse_UnparseableVendorValue_FallsBackToConventionalHeader()
    {
        using var response = Response(
            ("anthropic-ratelimit-requests-limit", "lots"),
            ("x-ratelimit-limit-requests", "500"));

        ShippedProviderContracts.RateLimitHeaders.Parse("openai", response, Now).RequestsLimit.ShouldBe(500);
    }

    [Fact]
    public void Parse_ConventionalHeadersOnly_ReadsRequestAndTokenBudgets()
    {
        using var response = Response(
            ("x-ratelimit-limit-requests", "500"),
            ("x-ratelimit-remaining-requests", "499"),
            ("x-ratelimit-reset-requests", "6m0s"),
            ("x-ratelimit-limit-tokens", "30000"),
            ("x-ratelimit-remaining-tokens", "29000"),
            ("x-ratelimit-reset-tokens", "1s"));

        var snapshot = ShippedProviderContracts.RateLimitHeaders.Parse("openai", response, Now);

        snapshot.Provider.ShouldBe("openai");
        snapshot.RequestsLimit.ShouldBe(500);
        snapshot.RequestsRemaining.ShouldBe(499);
        snapshot.RequestsResetUtc.ShouldBe(Now.AddMinutes(6));
        snapshot.TokensLimit.ShouldBe(30000);
        snapshot.TokensRemaining.ShouldBe(29000);
        snapshot.TokensResetUtc.ShouldBe(Now.AddSeconds(1));
        snapshot.InputTokensLimit.ShouldBeNull();
        snapshot.OutputTokensLimit.ShouldBeNull();
        snapshot.ObservedAtUtc.ShouldBe(Now);
    }

    [Fact]
    public void Parse_VendorInputAndOutputBudgets_AreReadFromTheDialect()
    {
        using var response = Response(
            ("anthropic-ratelimit-input-tokens-limit", "40000"),
            ("anthropic-ratelimit-input-tokens-remaining", "39000"),
            ("anthropic-ratelimit-input-tokens-reset", "2026-09-25T07:01:00Z"),
            ("anthropic-ratelimit-output-tokens-limit", "8000"),
            ("anthropic-ratelimit-output-tokens-remaining", "7000"),
            ("anthropic-ratelimit-output-tokens-reset", "2026-09-25T07:02:00Z"));

        var snapshot = ShippedProviderContracts.RateLimitHeaders.Parse("anthropic", response, Now);

        snapshot.InputTokensLimit.ShouldBe(40000);
        snapshot.InputTokensRemaining.ShouldBe(39000);
        snapshot.InputTokensResetUtc.ShouldBe(Now.AddMinutes(1));
        snapshot.OutputTokensLimit.ShouldBe(8000);
        snapshot.OutputTokensRemaining.ShouldBe(7000);
        snapshot.OutputTokensResetUtc.ShouldBe(Now.AddMinutes(2));
    }

    [Fact]
    public void Parse_NewProviderDialect_IsReadWithoutHostChanges()
    {
        var reader = new RateLimitHeaderReader([new ExampleDialect()]);
        using var response = Response(("example-requests-limit", "7"), ("x-ratelimit-limit-requests", "9"));

        reader.Parse("example", response, Now).RequestsLimit.ShouldBe(7);
    }

    [Fact]
    public void ResolveProvider_NewProviderClaim_IsAttributedWithoutHostChanges()
    {
        var resolver = new ProviderHostResolver([new ExampleHostClaim()]);

        resolver.ResolveProvider(new Uri("https://api.example.test/v1")).ShouldBe("example");
        resolver.ResolveProvider(new Uri("https://notexample.test/v1")).ShouldBeNull();
    }

    private static HttpResponseMessage Response(params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        foreach (var (name, value) in headers)
            response.Headers.Add(name, value);
        return response;
    }

    private sealed class ExampleDialect : IRateLimitHeaderDialect
    {
        public int Precedence => 0;

        public RateLimitHeaderNames Names { get; } = new() { RequestsLimit = "example-requests-limit" };
    }

    private sealed class ExampleHostClaim : IProviderHostClaim
    {
        public string ProviderId => "example";

        public IReadOnlyList<string> Domains { get; } = ["example.test"];
    }
}
