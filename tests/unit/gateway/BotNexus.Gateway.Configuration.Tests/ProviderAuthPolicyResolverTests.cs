using BotNexus.Gateway.Configuration;
using Shouldly;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// A resolved context captures every configured provider's credential declaration, which can be a raw
/// API key, so it must not leak through the diagnostic text a record prints by default.
/// </summary>
public sealed class ProviderAuthPolicyResolverTests
{
    [Fact]
    public void ResolvedContext_ToString_OmitsEveryConfiguredDeclaration()
    {
        var config = new PlatformConfig
        {
            Providers = new()
            {
                ["mine"] = new ProviderConfig { Type = "plain", ApiKey = "selected-secret" },
                ["other"] = new ProviderConfig { Type = "plain", ApiKey = "other-secret" },
            },
        };

        var text = new ProviderAuthPolicyResolver([]).Resolve("mine", config).ToString();

        text.ShouldNotContain("selected-secret");
        text.ShouldNotContain("other-secret");
        text.ShouldContain("mine");
    }
}
