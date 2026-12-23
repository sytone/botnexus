using System.Text.Json;
using BotNexus.Domain.Serialization;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Domain.Tests;

public sealed class ContextFieldCompatibilityTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = ContextFieldAliases.CreateResolver()
    };

    [Fact]
    public void AgentCustomization_ExposesCanonicalContextOverride()
    {
        typeof(EmbodyCustomizations).GetProperty("SystemContextOverride").ShouldNotBeNull();
    }

    [Theory]
    [InlineData("{\"systemPromptOverride\":\"legacy\"}", "legacy")]
    [InlineData("{\"systemContextOverride\":\"canonical\"}", "canonical")]
    [InlineData("{\"systemPromptOverride\":\"legacy\",\"systemContextOverride\":\"canonical\"}", "canonical")]
    [InlineData("{\"systemContextOverride\":\"canonical\",\"systemPromptOverride\":\"legacy\"}", "canonical")]
    [InlineData("{\"systemPromptOverride\":\"legacy\",\"systemContextOverride\":null}", null)]
    [InlineData("{\"systemContextOverride\":null,\"systemPromptOverride\":\"legacy\"}", null)]
    public void Read_AcceptsLegacyFieldsAndCanonicalValuesWinIndependentlyOfOrder(string json, string? expected)
    {
        var customization = JsonSerializer.Deserialize<EmbodyCustomizations>(json, Options)
            ?? throw new InvalidOperationException("Customization was not deserialized.");

        customization.SystemContextOverride.ShouldBe(expected);
    }

    [Fact]
    public void Write_UsesCanonicalNamesAndKeepsAliasStateOutOfRecordEquality()
    {
        var legacy = JsonSerializer.Deserialize<EmbodyCustomizations>("{\"systemPromptOverride\":\"same\"}", Options);
        var canonical = JsonSerializer.Deserialize<EmbodyCustomizations>("{\"systemContextOverride\":\"same\"}", Options);
        legacy.ShouldBe(canonical);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(legacy, Options));
        document.RootElement.GetProperty("systemContextOverride").GetString().ShouldBe("same");
        document.RootElement.TryGetProperty("systemPromptOverride", out _).ShouldBeFalse();
    }

    [Fact]
    public void ApiCompatibility_EmitsLegacyFieldsWithoutChangingCanonicalValues()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = ContextFieldAliases.CreateResolver(includeLegacyOutput: true)
        };
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(
            new EmbodyCustomizations { SystemContextOverride = "same" }, options));

        document.RootElement.GetProperty("systemContextOverride").GetString().ShouldBe("same");
        document.RootElement.GetProperty("systemPromptOverride").GetString().ShouldBe("same");
    }

    [Fact]
    public void Read_RejectsMalformedLegacyValuesRatherThanReturningSuccess()
    {
        Should.Throw<JsonException>(() =>
            JsonSerializer.Deserialize<EmbodyCustomizations>("{\"systemPromptOverride\":42}", Options));
    }
}
