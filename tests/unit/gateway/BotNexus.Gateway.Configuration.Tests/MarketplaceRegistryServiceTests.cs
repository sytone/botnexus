using BotNexus.Domain.Primitives;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>Identity rules for marketplace registrations; the store-backed registry tests are in the integration project.</summary>
public sealed class MarketplaceRegistryServiceTests
{
    [Theory]
    [InlineData("../escape")]
    [InlineData("UPPER")]
    [InlineData("with.dot")]
    [InlineData("two--hyphens")]
    [InlineData(" spaced ")]
    [InlineData("trailing\n")]
    [InlineData("")]
    public void Identity_RejectsNonCanonicalConfigurationPaths(string id) => MarketplaceId.TryFrom(id, out _).ShouldBeFalse();
}
