using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Gateway.Abstractions.Configuration;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Spectre.Console;

namespace BotNexus.Cli.Tests;

[Collection("AnsiConsole")]
public sealed class ExtensionConfigPathCommandTests
{
    [Theory]
    [InlineData("metadata")]
    [InlineData("isolationOptions")]
    public async Task ExecuteSetAsync_NullableOpaqueWholeProperty_ReplacesAndClears(string property)
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-4540-nullable", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        var originalConsole = AnsiConsole.Console;
        using var output = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(path,
                """{"agents":{"alpha":{"displayName":"sibling","provider":"copilot","model":"gpt-4.1"}}}""");
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output), Ansi = AnsiSupport.No
            });
            var commands = new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation);
            var key = "agents.alpha." + property;
            foreach (var raw in new[] { "{\"keep\":17,\"parent\":{}}", "null", "{\"replacement\":true}" })
            {
                output.GetStringBuilder().Clear();
                (await commands.ExecuteSetAsync(key, raw, path, false, CancellationToken.None)).ShouldBe(0, output.ToString());
                var root = JsonNode.Parse(await File.ReadAllTextAsync(path)).ShouldBeOfType<JsonObject>();
                var agent = root["agents"].ShouldBeOfType<JsonObject>()["alpha"].ShouldBeOfType<JsonObject>();
                agent.ContainsKey(property).ShouldBeTrue();
                JsonNode.DeepEquals(agent[property], JsonNode.Parse(raw)).ShouldBeTrue();
                agent["displayName"].ShouldNotBeNull().GetValue<string>().ShouldBe("sibling");
            }
        }
        finally
        {
            AnsiConsole.Console = originalConsole;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"parent\":false}", "parent.child")]
    [InlineData("{\"items\":[]}", "items[1].name")]
    [InlineData("{\"items\":[false]}", "items[0].name")]
    public async Task ExecuteSetAsync_LatestShapeChangesAfterPreflight_RejectsWithoutWriting(string latest, string suffix)
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-4540-race", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        var originalConsole = AnsiConsole.Console;
        using var output = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(path,
                """{"gateway":{"extensions":{"sample":{"parent":{},"items":[{"name":"a"},{"name":"b"}]}}}}""");
            var latestDocument = "{\"gateway\":{\"extensions\":{\"sample\":" + latest + "}}}";
            var resolver = new BeforePersistResolver(() => File.WriteAllText(path, latestDocument));
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output), Ansi = AnsiSupport.No
            });
            var key = "gateway.extensions.sample." + suffix;
            (await new ConfigCommands(resolver, CliTestConfiguration.Mutation).ExecuteSetAsync(key, "changed", path, false,
                CancellationToken.None)).ShouldBe(1, output.ToString());
            resolver.Replaced.ShouldBeTrue();
            output.ToString().ShouldContain(key);
            (await File.ReadAllTextAsync(path)).ShouldBe(latestDocument);
        }
        finally
        {
            AnsiConsole.Console = originalConsole;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class BeforePersistResolver(Action replace) : IConfigPathResolver
    {
        private readonly ConfigPathResolver _inner = new();
        public bool Replaced { get; private set; }

        public bool TrySetValue(object config, string path, object? value, out string error)
            => _inner.TrySetValue(config, path, value, out error);

        public bool TryGetValue(object config, string path, out object? value, out string error)
        {
            var result = _inner.TryGetValue(config, path, out value, out error);
            if (result)
            {
                replace();
                Replaced = true;
            }
            return result;
        }

        public IReadOnlyList<string> GetAvailablePaths(object config) => _inner.GetAvailablePaths(config);
    }

    [Fact]
    public async Task ExecuteSetAsync_RootExtensionArray_PersistsAddressedElement()
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-4540-array", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "config.json");
        var originalConsole = AnsiConsole.Console;
        using var output = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(path,
                """{"gateway":{"extensions":{"sample":[{"name":"old","keep":17}]}}}""");
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output), Ansi = AnsiSupport.No
            });
            var commands = new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation);
            const string key = "gateway.extensions.sample[0].name";
            (await commands.ExecuteSetAsync(key, "new", path, false, CancellationToken.None)).ShouldBe(0, output.ToString());
            var root = JsonNode.Parse(await File.ReadAllTextAsync(path)).ShouldBeOfType<JsonObject>();
            var item = root["gateway"].ShouldBeOfType<JsonObject>()["extensions"].ShouldBeOfType<JsonObject>()
                ["sample"].ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>();
            item["name"].ShouldNotBeNull().GetValue<string>().ShouldBe("new");
            item["keep"].ShouldNotBeNull().GetValue<int>().ShouldBe(17);
            output.GetStringBuilder().Clear();
            (await commands.ExecuteGetAsync(key, path, false, CancellationToken.None)).ShouldBe(0);
            JsonNode.Parse(output.ToString()).ShouldNotBeNull().GetValue<string>().ShouldBe("new");
        }
        finally
        {
            AnsiConsole.Console = originalConsole;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
