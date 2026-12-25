using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>Store-free half of the #3842 post-configure normalisation tests; the store-backed half is in the integration project.</summary>
public sealed class PostConfigureStoreNormalisationTests
{
    [Fact]
    public void PostConfigure_UndefinedSkillsBindingArtifacts_RemainSerializable()
    {
        var config = new PlatformConfig
        {
            AgentDefaults = new AgentDefaultsConfig { Skills = default(JsonElement) },
            Agents = new Dictionary<string, AgentDefinitionConfig>
            {
                ["alpha"] = new() { Skills = default(JsonElement) }
            }
        };
        var configuration = new ConfigurationBuilder().Build();

        new PlatformConfigPostConfigure(configuration).PostConfigure(Options.DefaultName, config);

        config.AgentDefaults.Skills.ShouldBeNull();
        config.Agents["alpha"].Skills.ShouldBeNull();
        Should.NotThrow(() => JsonSerializer.Serialize(config));
    }
}
