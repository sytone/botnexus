using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Writers;
using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration.Tests;

public sealed class CoreSkillsUpgradeTests
{
    [Fact]
    public void Load_Utf8BomConfiguration_PreservesLegacySkillsDuringStartupSnapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), "skills-upgrade-bom", "config.json");
        var fs = new MockFileSystem();
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("""
            {"agents":{"defaults":{"extensions":{"botnexus-skills":{"enabled":false,"allowed":["reviewed"]}}}}}
            """)).ToArray();
        fs.AddFile(path, new MockFileData(bytes));

        var config = PlatformConfigurationSources.BuildSnapshot(path, fs);

        config.AgentDefaults?.Skills?.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        config.AgentDefaults?.Skills?.GetProperty("allowed")[0].GetString().ShouldBe("reviewed");
    }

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
            var writer = ConfigWriterFactory.Create(path, fs);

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

    [Theory]
    [InlineData("""{"agents":{"worker":{"skills":[],"extensions":{"botnexus-skills":{"enabled":false}}}}}""")]
    [InlineData("""{"agents":{"worker":{"extensions":{"botnexus-skills":[]}}}}""")]
    [InlineData("""{"agents":{"worker":{"skills":{},"Skills":{},"extensions":{"botnexus-skills":{}}}}}""")]
    public void Apply_InvalidOrAmbiguousSettings_LeavesDocumentUnchanged(string json)
    {
        var document = ConfigDocument.Parse(json);
        var before = document.ToJsonString();

        Should.Throw<InvalidOperationException>(() => CoreSkillsMigration.Apply(document));

        document.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public void Apply_DisabledLegacyDeployment_PreservesOptOutAndCanBeEnabledAfterUpgrade()
    {
        var document = ConfigDocument.Parse("""
            {"agents":{"worker":{"extensions":{"botnexus-skills":{"enabled":true,"autoLoad":["example"]}}}}}
            """);

        CoreSkillsMigration.Apply(document, legacyExtensionDisabled: true).ShouldBeTrue();

        document.GetBool("agents.defaults.skills.enabled").ShouldBeFalse();
        document.GetBool("agents.worker.skills.enabled").ShouldBeFalse();
        document.Set("agents.worker.skills.enabled", true);
        CoreSkillsMigration.Apply(document, legacyExtensionDisabled: true).ShouldBeFalse();
        document.GetBool("agents.worker.skills.enabled").ShouldBeTrue();
    }

    [Fact]
    public void Apply_LegacyGatewayDefaults_MigratesBeforeRemovingTheRetiredBag()
    {
        var document = ConfigDocument.Parse("""
            {"gateway":{"extensions":{"enabled":false,"defaults":{"botnexus-skills":{"allowSkillCreation":false}}}}}
            """);

        CoreSkillsMigration.Apply(document).ShouldBeTrue();

        document.GetBool("agents.defaults.skills.allowSkillCreation").ShouldBeFalse();
        document.GetBool("agents.defaults.skills.enabled").ShouldBeFalse();
        document.GetBool("gateway.extensionLoader.enabled").ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"gateway":{"extensionLoader":{"enabled":false}}}""")]
    [InlineData("""{"gateway":{"extensionLoader":{"enabled":false}},"agents":{"defaults":{"skills":{"allowSkillCreation":false}}}}""")]
    public void Apply_DisabledLoaderWithoutLegacyFilesOrSettings_PreservesOptOutWithoutOverridingLaterEdits(string json)
    {
        var document = ConfigDocument.Parse(json);

        CoreSkillsMigration.Apply(document).ShouldBeTrue();
        document.GetBool("agents.defaults.skills.enabled").ShouldBeFalse();
        document.Set("agents.defaults.skills.enabled", true);

        CoreSkillsMigration.Apply(document).ShouldBeFalse();
        document.GetBool("agents.defaults.skills.enabled").ShouldBeTrue();
    }

    [Fact]
    public void Apply_CaseVariantLegacyPermission_UsesItsLastAuthoredValueWhenFillingNativeSettings()
    {
        var document = ConfigDocument.Parse("""
            {"agents":{"defaults":{"skills":{"maxLoadedSkills":4},
                "extensions":{"botnexus-skills":{"enabled":true,"Enabled":false}}}}}
            """);

        CoreSkillsMigration.Apply(document).ShouldBeTrue();

        document.GetBool("agents.defaults.skills.Enabled").ShouldBeFalse();
    }

    [Fact]
    public void Load_LegacySkills_MovesBothScopesWithoutLosingRestrictionsOrEvidence()
    {
        var path = Path.Combine(Path.GetTempPath(), "skills-upgrade", "config.json");
        var fs = new MockFileSystem();
        fs.AddFile(path, new MockFileData("""
            {
              "agents": {
                "defaults": {
                  "extensions": {
                    "botnexus-skills": {
                      "enabled": false,
                      "allowSharedSkillManagement": false,
                      "securityAcknowledgements": [
                        { "skill": "reviewed", "ruleId": "dangerous-exec", "file": "scripts/run.ps1",
                          "sha256": "reviewed-hash", "reason": "reviewed", "future": null }
                      ],
                      "futureSetting": { "nested": [1, null, false] }
                    },
                    "other": { "enabled": true }
                  }
                },
                "worker": {
                  "extensions": {
                    "botnexus-skills": { "autoLoad": ["reviewed"], "allowSkillDeletion": false }
                  }
                }
              }
            }
            """));

        var config = PlatformConfigLoader.Load(path, validateOnLoad: false, fileSystem: fs);
        var defaults = JsonSerializer.SerializeToNode(config.AgentDefaults);
        var named = JsonSerializer.SerializeToNode(config.Agents?["worker"]);

        var skills = defaults?["Skills"];
        skills.ShouldNotBeNull();
        skills["enabled"]?.GetValue<bool>().ShouldBeFalse();
        skills["allowSharedSkillManagement"]?.GetValue<bool>().ShouldBeFalse();
        skills["securityAcknowledgements"]?[0]?["future"].ShouldBeNull();
        skills["securityAcknowledgements"]?[0]?["sha256"]?.GetValue<string>().ShouldBe("reviewed-hash");
        skills["futureSetting"]?["nested"]?.AsArray().Count.ShouldBe(3);
        defaults?["Extensions"]?["botnexus-skills"].ShouldBeNull();
        defaults?["Extensions"]?["other"]?["enabled"]?.GetValue<bool>().ShouldBeTrue();
        named?["Skills"]?["autoLoad"]?[0]?.GetValue<string>().ShouldBe("reviewed");
        named?["Skills"]?["allowSkillDeletion"]?.GetValue<bool>().ShouldBeFalse();
        named?["Extensions"]?["botnexus-skills"].ShouldBeNull();
    }

    [Fact]
    public void Load_CanonicalSkills_WinsPerPropertyWhileRetainingUnmigratedProperties()
    {
        var path = Path.Combine(Path.GetTempPath(), "skills-upgrade", "config.json");
        var fs = new MockFileSystem();
        fs.AddFile(path, new MockFileData("""
            {
              "agents": {
                "worker": {
                  "skills": { "enabled": false, "allowed": null, "maxLoadedSkills": 3 },
                  "extensions": {
                    "botnexus-skills": { "enabled": true, "allowed": ["legacy"], "maxLoadedSkills": 7,
                                         "allowSkillCreation": false }
                  }
                }
              }
            }
            """));

        var config = PlatformConfigLoader.Load(path, validateOnLoad: false, fileSystem: fs);
        var named = JsonSerializer.SerializeToNode(config.Agents?["worker"]);
        var skills = named?["Skills"];
        skills.ShouldNotBeNull();

        skills["enabled"]?.GetValue<bool>().ShouldBeFalse();
        skills["allowed"].ShouldBeNull();
        skills["maxLoadedSkills"]?.GetValue<int>().ShouldBe(3);
        skills["allowSkillCreation"]?.GetValue<bool>().ShouldBeFalse();
        named?["Extensions"]?["botnexus-skills"].ShouldBeNull();
    }
}
