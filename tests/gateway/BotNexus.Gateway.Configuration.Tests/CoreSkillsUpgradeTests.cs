using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotNexus.Gateway.Configuration.Tests;

public sealed class CoreSkillsUpgradeTests
{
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
