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
    public void AgentCustomization_DoesNotExposeRetiredContextOverride()
    {
        typeof(EmbodyCustomizations).GetProperty("SystemContextOverride").ShouldBeNull();
    }

    [Theory]
    [InlineData("{\"systemPromptOverride\":\"legacy\"}")]
    [InlineData("{\"systemContextOverride\":\"canonical\"}")]
    [InlineData("{\"systemPromptOverride\":\"legacy\",\"systemContextOverride\":\"canonical\"}")]
    public void Read_DoesNotRestoreRetiredContextOverride(string json)
    {
        var customization = JsonSerializer.Deserialize<EmbodyCustomizations>(json, Options)
            ?? throw new InvalidOperationException("Customization was not deserialized.");

        customization.ShouldBe(EmbodyCustomizations.Default);
    }

    [Fact]
    public void Write_DoesNotEmitRetiredContextOverride()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(EmbodyCustomizations.Default, Options));
        document.RootElement.TryGetProperty("systemContextOverride", out _).ShouldBeFalse();
        document.RootElement.TryGetProperty("systemPromptOverride", out _).ShouldBeFalse();
    }

    [Fact]
    public void Read_IgnoresMalformedRetiredContextOverride()
    {
        var customization = JsonSerializer.Deserialize<EmbodyCustomizations>(
            "{\"systemPromptOverride\":42}", Options);

        customization.ShouldBe(EmbodyCustomizations.Default);
    }
}
