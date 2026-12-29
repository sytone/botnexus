using BotNexus.Agent.Providers.Core.ModelFamilies;
using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

/// <summary>
/// Pins how prompt building turns a provider instance id into the family fallback (#3104) without
/// naming a provider: the provider packages declare the mapping, this resolver only consults them.
/// </summary>
public sealed class ProviderModelFamilyHintsTests
{
    private sealed class FixedHint(string providerId, string family) : IProviderModelFamilyHint
    {
        public string? FamilyFor(string id) => string.Equals(id, providerId, StringComparison.OrdinalIgnoreCase) ? family : null;
    }

    private static readonly ProviderModelFamilyHints Hints = new(
    [
        new FixedHint("vendor-a", ModelFamilyDetector.Claude),
        new FixedHint("vendor-b", ModelFamilyDetector.Gpt)
    ]);

    [Theory]
    [InlineData("vendor-a", ModelFamilyDetector.Claude)]
    [InlineData("vendor-b", ModelFamilyDetector.Gpt)]
    [InlineData("VENDOR-B", ModelFamilyDetector.Gpt)]
    [InlineData("  vendor-a  ", ModelFamilyDetector.Claude)]
    public void For_ReturnsTheFamilyTheOwningProviderDeclares(string providerId, string expected)
    {
        Hints.For(providerId).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("multi-vendor-broker")]
    public void For_ReturnsNull_WhenNoProviderDeclaresAFamily(string? providerId)
    {
        Hints.For(providerId).ShouldBeNull();
    }

    [Fact]
    public void For_WithNoRegisteredHints_ReturnsNull()
    {
        new ProviderModelFamilyHints([]).For("vendor-a").ShouldBeNull();
    }
}