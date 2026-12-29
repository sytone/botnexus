using Shouldly;

namespace BotNexus.Agent.Providers.Core.Cli.Tests;

/// <summary>
/// The provider CLI records that carry secrets must not reveal them when formatted, so a record
/// interpolated into a log line or a failure message cannot leak a credential.
/// </summary>
public sealed class CredentialRecordRedactionTests
{
    [Fact]
    public void OAuthCredentialRecord_ToString_omits_both_tokens()
    {
        var record = new OAuthCredentialRecord(
            "oauth", "refresh-secret-123", "access-secret-456", 1700000000000, "https://api.example.test", "example.ghe.com");

        var text = record.ToString();

        text.ShouldNotContain("refresh-secret-123");
        text.ShouldNotContain("access-secret-456");
        text.ShouldContain("Type = oauth");
        text.ShouldContain("ExpiresUnixMs = 1700000000000");
        text.ShouldContain("Endpoint = https://api.example.test");
        text.ShouldContain("Host = example.ghe.com");
    }

    [Fact]
    public void ProviderSetupResult_ToString_omits_the_api_key()
    {
        var result = new ProviderSetupResult("sk-live-secret-789")
        {
            BaseUrl = "https://api.example.test/v1",
            Api = "openai-completions",
            DefaultModel = "gpt-test",
        };

        var text = result.ToString();

        text.ShouldNotContain("sk-live-secret-789");
        text.ShouldContain("BaseUrl = https://api.example.test/v1");
        text.ShouldContain("Api = openai-completions");
        text.ShouldContain("DefaultModel = gpt-test");
    }
}
