using System.Text.Json;
using BotNexus.Agent.Providers.Core.Authentication;
using Shouldly;

namespace BotNexus.Agent.Providers.Core.Tests.Authentication;

/// <summary>
/// A stored credential snapshot travels through provider policies and the records they return, so
/// its tokens must not leak through either diagnostic surface a record has by default.
/// </summary>
public sealed class StoredProviderCredentialTests
{
    private static readonly StoredProviderCredential Credential = new(
        StoredProviderCredential.OAuthType, "refresh-secret", "access-secret", 42, "https://api.example.test", "acme.example");

    [Fact]
    public void ToString_OmitsBothTokens()
    {
        var text = Credential.ToString();

        text.ShouldNotContain("refresh-secret");
        text.ShouldNotContain("access-secret");
        text.ShouldContain("acme.example");
    }

    [Fact]
    public void ToString_OfAContainingRecord_OmitsBothTokens()
    {
        var text = new ProviderAccountEvidence(Credential, [Credential], []).ToString();

        text.ShouldNotContain("refresh-secret");
        text.ShouldNotContain("access-secret");
    }

    [Fact]
    public void Serialization_OmitsBothTokens()
    {
        var json = JsonSerializer.Serialize(Credential);

        json.ShouldNotContain("refresh-secret");
        json.ShouldNotContain("access-secret");
        json.ShouldContain("acme.example");
    }

    [Fact]
    public void AccountScope_ToStringAndSerialization_OmitTheAccountToken()
    {
        var scope = new ProviderAccountScope("acme", "acme:work", "acme.example", "account-secret");

        scope.ToString().ShouldNotContain("account-secret");
        var json = JsonSerializer.Serialize(scope);
        json.ShouldNotContain("account-secret");
        json.ShouldContain("acme:work");
    }
}
