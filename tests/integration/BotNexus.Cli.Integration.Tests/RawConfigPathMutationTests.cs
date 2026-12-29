using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Cli.Tests;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Integration.Tests;

/// <summary>
/// #2057 raw config-path mutation scenarios that compare the file-only and real <c>config.sqlite</c>
/// authorities through the same canary document.
/// </summary>
[Collection("AnsiConsole")]
public sealed class RawConfigPathMutationTests : RawConfigPathMutationTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Config_set_whole_capacity_map_survives_runtime_materialization(bool enableStore)
    {
        const string map = """
            {"Model.1":{"contextWindow":100000,"maxTokens":1000},
             "model.1":{"contextWindow":200000,"maxTokens":2000},
             "vendor:model":{"contextWindow":300000,"maxTokens":3000}}
            """;
        if (enableStore)
        {
            var storePath = ConfigStoreBootstrap.ResolveStorePath(ConfigPath, new System.IO.Abstractions.FileSystem());
            await ConfigStoreBootstrap.PopulateAsync(storePath, ReadRoot());
        }

        var commands = new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation);
        var exitCode = await commands.ExecuteSetAsync("providers.copilot.chat.modelCapacities", map,
            ConfigPath, verbose: false, CancellationToken.None);
        exitCode.ShouldBe(0);
        var config = PlatformConfigurationSources.BuildMonitor(ConfigPath, providerAuth: null).CurrentValue;
        var capacities = config.Providers.ShouldNotBeNull()["copilot"].Chat.ShouldNotBeNull().ModelCapacities;
        capacities.Count.ShouldBe(3);
        capacities["Model.1"].ContextWindow.ShouldBe(100000);
        capacities["Model.1"].MaxTokens.ShouldBe(1000);
        capacities["model.1"].ContextWindow.ShouldBe(200000);
        capacities["model.1"].MaxTokens.ShouldBe(2000);
        capacities["vendor:model"].ContextWindow.ShouldBe(300000);
        capacities["vendor:model"].MaxTokens.ShouldBe(3000);
        capacities.ContainsKey("MODEL.1").ShouldBeFalse();
        Output.GetStringBuilder().Clear();
        (await commands.ExecuteGetAsync("providers.copilot.chat.modelCapacities", ConfigPath,
            verbose: false, CancellationToken.None)).ShouldBe(0);
        var printed = JsonNode.Parse(Output.ToString()).ShouldBeOfType<JsonObject>();
        printed.Count.ShouldBe(3);
        printed["Model.1"].ShouldBeOfType<JsonObject>()["contextWindow"].ShouldNotBeNull().GetValue<int>().ShouldBe(100000);
        printed["model.1"].ShouldBeOfType<JsonObject>()["maxTokens"].ShouldNotBeNull().GetValue<int>().ShouldBe(2000);
        printed["vendor:model"].ShouldBeOfType<JsonObject>()["contextWindow"].ShouldNotBeNull().GetValue<int>().ShouldBe(300000);
        AssertCanariesSurvive();
        if (enableStore)
            ConfigStoreBootstrap.ReleaseConnections(ConfigStoreBootstrap.ResolveStorePath(ConfigPath,
                new System.IO.Abstractions.FileSystem()));
    }
}
