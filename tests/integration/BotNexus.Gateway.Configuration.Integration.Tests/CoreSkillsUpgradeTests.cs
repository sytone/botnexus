using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Writers;

namespace BotNexus.Gateway.Configuration.Integration.Tests;

/// <summary>
/// Core-skills upgrade against a home whose <c>config.sqlite</c> is discovered beside
/// <c>config.json</c>, with the projection file absent, corrupt or conflicting.
/// </summary>
public sealed class CoreSkillsUpgradeTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("{broken projection")]
    [InlineData("""{"agents":{"defaults":{"extensions":{"botnexus-skills":{"enabled":true,"maxLoadedSkills":999}}}}}""")]
    public async Task Upgrade_StoreAuthority_PreservesSqliteSettingsRegardlessOfProjection(string? projection)
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-skills-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        var fs = new FileSystem();
        var storePath = ConfigStoreBootstrap.ResolveStorePath(path, fs);
        var store = new SqliteConfigStore($"Data Source={storePath}");
        try
        {
            await store.WriteDocumentAsync(JsonNode.Parse("""
                {"agents":{"defaults":{"extensions":{"botnexus-skills":{"enabled":false,"maxLoadedSkills":4,"future":null}}}},
                 "providers":{"unrelated":{"apiKey":"test-placeholder"}}}
                """).ShouldBeOfType<JsonObject>());
            if (projection is not null)
                await File.WriteAllTextAsync(path, projection);
            var writer = ConfigWriterFactory.Create(path, fs, NoProviderAuthRules.Validator());

            await CoreSkillsMigration.UpgradeAsync(writer);
            var first = (await writer.ReadDocumentAsync()).ToJsonString();
            await CoreSkillsMigration.UpgradeAsync(writer);

            (await writer.ReadDocumentAsync()).ToJsonString().ShouldBe(first);
            var persisted = JsonNode.Parse(first);
            persisted?["agents"]?["defaults"]?["skills"]?["enabled"]?.GetValue<bool>().ShouldBeFalse();
            persisted?["agents"]?["defaults"]?["skills"]?["maxLoadedSkills"]?.GetValue<int>().ShouldBe(4);
            persisted?["agents"]?["defaults"]?["extensions"]?["botnexus-skills"].ShouldBeNull();
            persisted?["providers"]?["unrelated"]?["apiKey"]?.GetValue<string>().ShouldBe("test-placeholder");
            File.Exists(path).ShouldBe(projection is not null);
            var effective = PlatformConfigurationSources.BuildSnapshotForHome(directory);
            effective.AgentDefaults?.Skills?.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(directory, recursive: true);
        }
    }
}
