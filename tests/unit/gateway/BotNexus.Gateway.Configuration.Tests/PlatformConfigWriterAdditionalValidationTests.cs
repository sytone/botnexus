using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Gateway.Configuration.Tests;

public sealed class PlatformConfigWriterAdditionalValidationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "botnexus-writer-validation", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UpdateSectionAsync_AdditionalValidationRejectsCandidateWithoutWriting()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.json");
        const string original = """{ "world": { "extensions": { "legacy": { "enabled": true } } } }""";
        await File.WriteAllTextAsync(path, original);
        var writer = new PlatformConfigWriter(path, new FileSystem());
        JsonObject? seenBefore = null;
        JsonObject? seenCandidate = null;

        Func<JsonObject, JsonObject, IReadOnlyList<string>> validation = (before, candidate) =>
        {
            seenBefore = before.DeepClone().AsObject();
            seenCandidate = candidate.DeepClone().AsObject();
            return ["rejected candidate"];
        };

        var ex = await Should.ThrowAsync<PlatformConfigSectionGuardException>(() =>
            writer.UpdateSectionAsync("world", JsonNode.Parse("""{ "extensions": { "legacy": { "enabled": false } } }""")!,
                additionalValidation: validation));

        ex.Message.ShouldContain("rejected candidate");
        seenBefore!["world"]!["extensions"]!["legacy"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();
        seenCandidate!["world"]!["extensions"]!["legacy"]!["enabled"]!.GetValue<bool>().ShouldBeFalse();
        (await File.ReadAllTextAsync(path)).ShouldBe(original);
    }

    [Fact]
    public async Task ProviderAuthRules_RejectAProviderSettingItsOwnerRefusesWithoutWriting()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "config.json");
        const string original = """{ "providers": { "plain": { "apiKey": "key" } } }""";
        await File.WriteAllTextAsync(path, original);
        var writer = new PlatformConfigWriter(
            path, new FileSystem(), backup: null, writer: null, pristineStore: null,
            new ProviderAuthConfigurationValidator(new ProviderAuthPolicyResolver([])));
        const string expected = "providers.plain.host is not supported by this provider type.";

        var errors = await writer.MutateValidatedAsync(
            root =>
            {
                root["providers"]!["plain"]!["host"] = "acme.example";
                return null;
            },
            "provider-host");

        errors.ShouldContain(expected);
        (await File.ReadAllTextAsync(path)).ShouldBe(original);
        writer.ValidateDocument("""{ "providers": { "plain": { "apiKey": "key", "host": "acme.example" } } }""")
            .ShouldContain(expected);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
