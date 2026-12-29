using BotNexus.Agent.Providers.Core.RateLimits;
using BotNexus.Gateway.Providers;

namespace BotNexus.Gateway.Tests.Providers;

/// <summary>
/// Pins how a request host is attributed to a provider from the provider packages' host claims: the
/// most specific claimed domain wins whatever order the claims are registered or named in, and a
/// domain two packages both claim is rejected when the resolver is built.
/// </summary>
public sealed class ProviderHostResolverTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveProvider_MostSpecificClaimedDomainWins_WhateverTheOrder(bool generalFirst)
    {
        IProviderHostClaim[] claims = generalFirst
            ? [new AGeneralClaim(), new ZSpecificClaim()]
            : [new ZSpecificClaim(), new AGeneralClaim()];
        var resolver = new ProviderHostResolver(claims);

        resolver.ResolveProvider(new Uri("https://inference.ai.azure.com/v1")).ShouldBe("specific");
        resolver.ResolveProvider(new Uri("https://eastus.inference.ai.azure.com/v1")).ShouldBe("specific");
        resolver.ResolveProvider(new Uri("https://models.ai.azure.com/v1")).ShouldBe("general");
        resolver.ResolveProvider(new Uri("https://ai.azure.com")).ShouldBe("general");
    }

    [Theory]
    [InlineData("https://notai.azure.com")]
    [InlineData("https://example.com")]
    public void ResolveProvider_UnclaimedHost_ReturnsNull(string uri)
        => new ProviderHostResolver([new AGeneralClaim()]).ResolveProvider(new Uri(uri)).ShouldBeNull();

    [Fact]
    public void ResolveProvider_NoUri_ReturnsNull()
        => new ProviderHostResolver([new AGeneralClaim()]).ResolveProvider(null).ShouldBeNull();

    [Fact]
    public void Construction_DomainClaimedByTwoProviders_Throws()
    {
        var ex = Should.Throw<InvalidOperationException>(
            () => new ProviderHostResolver([new AGeneralClaim(), new DuplicateGeneralClaim()]));

        ex.Message.ShouldContain("ai.azure.com");
    }

    [Fact]
    public void Construction_ClaimRepeatingItsOwnDomain_IsAccepted()
        => new ProviderHostResolver([new RepeatingClaim()])
            .ResolveProvider(new Uri("https://api.example.com")).ShouldBe("repeating");

    private sealed class AGeneralClaim : IProviderHostClaim
    {
        public string ProviderId => "general";
        public IReadOnlyList<string> Domains { get; } = ["ai.azure.com"];
    }

    private sealed class ZSpecificClaim : IProviderHostClaim
    {
        public string ProviderId => "specific";
        public IReadOnlyList<string> Domains { get; } = ["inference.ai.azure.com"];
    }

    private sealed class DuplicateGeneralClaim : IProviderHostClaim
    {
        public string ProviderId => "duplicate";
        public IReadOnlyList<string> Domains { get; } = ["AI.Azure.com"];
    }

    private sealed class RepeatingClaim : IProviderHostClaim
    {
        public string ProviderId => "repeating";
        public IReadOnlyList<string> Domains { get; } = ["api.example.com", "API.example.com"];
    }
}
