using System.Text.Json;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The gateway refresh and the CLI sign-in rewrite <c>auth.json</c> through one codec, so both read
/// the same entries from the same file and keep every field the other wrote.
/// </summary>
public sealed class AuthFileFormatTests
{
    [Fact]
    public void Parse_ReadsAnyPropertyCasingAndLetsALaterCasingOnlyDuplicateWin()
    {
        var entries = AuthFileFormat.Parse("""
            { "Mine": { "Access": "first" }, "mine": { "access": "second", "HOST": "acme.ghe.com" } }
            """);

        entries.Count.ShouldBe(1);
        entries["MINE"].Access.ShouldBe("second");
        entries["MINE"].Host.ShouldBe("acme.ghe.com");
    }

    [Fact]
    public void Serialize_KeepsEveryPersistedField()
    {
        var entry = new AuthFileEntry { Type = "oauth", Refresh = "r", Access = "a", Expires = 7, Endpoint = "https://api.example", Host = "acme.ghe.com" };

        var roundTripped = AuthFileFormat.Parse(AuthFileFormat.Serialize(new Dictionary<string, AuthFileEntry> { ["mine"] = entry }))["mine"];

        AuthFileFormat.SameContent(roundTripped, entry).ShouldBeTrue();
        roundTripped.Host.ShouldBe("acme.ghe.com");
        roundTripped.Endpoint.ShouldBe("https://api.example");
    }

    [Fact]
    public void Parse_NullEntry_IsDroppedAndTheOtherSignInsAreKept()
    {
        var entries = AuthFileFormat.Parse("""
            { "broken": null, "mine": { "access": "kept" }, "MINE-2": { "access": "gone" }, "mine-2": null }
            """);

        entries.Keys.ShouldBe(["mine"]);
        entries["mine"].Access.ShouldBe("kept");
    }

    [Theory]
    [InlineData("""{ "mine": { "access": "first" }, "MINE": { "access": "middle" }, "mine": null }""", null)]
    [InlineData("""{ "mine": { "access": "first" }, "MINE": { "access": "middle" }, "mine": { "access": "last" } }""", "last")]
    public void Parse_RepeatedNameAcrossCasings_AppliesEntriesInDocumentOrder(string json, string? expectedAccess)
    {
        var entries = AuthFileFormat.Parse(json);

        entries.TryGetValue("mine", out var entry).ShouldBe(expectedAccess is not null);
        entry?.Access.ShouldBe(expectedAccess);
    }

    [Fact]
    public void Parse_NonObjectDocument_IsRefused()
        => Should.Throw<JsonException>(() => AuthFileFormat.Parse("[]"));

    [Fact]
    public void Parse_JsonNull_IsEmpty()
        => AuthFileFormat.Parse("null").ShouldBeEmpty();
}
