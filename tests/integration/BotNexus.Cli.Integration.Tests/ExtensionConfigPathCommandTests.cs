using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using Spectre.Console;

namespace BotNexus.Cli.Integration.Tests;

/// <summary>
/// Extension config-path commands against the real <c>config.sqlite</c> authority: set/get must
/// toggle and preserve the canonical stored document whether the projection is absent, corrupt or
/// conflicting. The file-only rows of the nested-JSON theory stay beside the store rows so both
/// authorities are compared by the same scenario.
/// </summary>
[Collection("AnsiConsole")]
public sealed class ExtensionConfigPathCommandTests
{
    [Theory]
    [InlineData("defaults", "absent")]
    [InlineData("defaults", "corrupt")]
    [InlineData("defaults", "conflicting")]
    [InlineData("alpha", "absent")]
    [InlineData("alpha", "corrupt")]
    [InlineData("alpha", "conflicting")]
    public async Task ExecuteSetAsync_SymlinkPermission_TogglesCanonicalStore(string scope, string projection)
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-symlink-config", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, new FileSystem());
        var originalConsole = AnsiConsole.Console;
        using var output = new StringWriter();
        try
        {
            await ConfigStoreBootstrap.PopulateAsync(storePath, JsonNode.Parse("""
                {"agents":{"alpha":{"provider":"copilot","model":"gpt-4.1"},
                 "defaults":{"skills":{"maxLoadedSkills":7}}}}
                """).ShouldBeOfType<JsonObject>());
            if (projection != "absent")
                await File.WriteAllTextAsync(configPath, projection == "corrupt" ? "not json" :
                    """{"agents":{"defaults":{"skills":{"maxLoadedSkills":99}}}}""");
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output), Ansi = AnsiSupport.No
            });
            AnsiConsole.Console.Profile.Width = 300;
            var commands = new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation);
            var key = $"agents.{scope}.skills.allowSymlinkedSkills";

            foreach (var value in new[] { "true", "false" })
            {
                output.GetStringBuilder().Clear();
                (await commands.ExecuteSetAsync(key, value, configPath, false, CancellationToken.None))
                    .ShouldBe(0, output.ToString());
                output.GetStringBuilder().Clear();
                (await commands.ExecuteGetAsync(key, configPath, false, CancellationToken.None)).ShouldBe(0);
                output.ToString().Trim().ShouldBe(value);
            }

            output.GetStringBuilder().Clear();
            (await commands.ExecuteGetAsync("agents.defaults.skills.maxLoadedSkills",
                configPath, false, CancellationToken.None)).ShouldBe(0);
            output.ToString().Trim().ShouldBe("7");
        }
        finally
        {
            AnsiConsole.Console = originalConsole;
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("world.extensions.sample", false)]
    [InlineData("gateway.extensions.sample", false)]
    [InlineData("agents.alpha.extensions.sample", false)]
    [InlineData("agents.defaults.extensions.sample", false)]
    [InlineData("world.extensions.sample", true)]
    [InlineData("gateway.extensions.sample", true)]
    [InlineData("agents.alpha.extensions.sample", true)]
    [InlineData("agents.defaults.extensions.sample", true)]
    public async Task ExecuteSetAsync_NestedJson_PreservesCanonicalDocument(string prefix, bool fileOnly)
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-4540", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, "config.json");
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, new FileSystem());
        var originalConsole = AnsiConsole.Console;
        using var output = new StringWriter();
        try
        {
            var expected = JsonNode.Parse("""
                {"gateway":{"listenUrl":"http://localhost:5099"},
                 "world":{"extensions":{"sample":{"Settings":{"enabled":true,"keep":17},"items":[{"name":"old","keep":true}]}}},
                 "agents":{"alpha":{"provider":"copilot","model":"gpt-4.1"},"defaults":{"toolTimeoutSeconds":123}},
                 "futureRoot":{"empty":[],"explicitNull":null}}
                """).ShouldBeOfType<JsonObject>();
            // Every scope receives the same opaque extension fixture; whole-document equality
            // below detects sibling loss, key recasing, shape drift and unrelated defaults.
            var segments = prefix.Split('.');
            var parent = expected;
            foreach (var segment in segments[..^1])
            {
                if (parent[segment] is not JsonObject child)
                {
                    child = new JsonObject();
                    parent[segment] = child;
                }
                parent = child;
            }
            parent[segments[^1]] = JsonNode.Parse("""{"Settings":{"enabled":true,"keep":17},"items":[{"name":"old","keep":true}]}""");
            if (fileOnly)
                await File.WriteAllTextAsync(configPath, expected.ToJsonString());
            else
                await ConfigStoreBootstrap.PopulateAsync(storePath, expected);
            File.Exists(configPath).ShouldBe(fileOnly);
            AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output),
                Ansi = AnsiSupport.No,
                ColorSystem = ColorSystemSupport.NoColors
            });
            AnsiConsole.Console.Profile.Width = 300;
            var commands = new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation);
            var key = prefix + ".settings.enabled";
            (await commands.ExecuteGetAsync(key, configPath, false, CancellationToken.None)).ShouldBe(0, output.ToString());
            output.ToString().Trim().ShouldBe("true");
            File.Exists(configPath).ShouldBe(fileOnly);
            output.GetStringBuilder().Clear();
            (await commands.ExecuteSetAsync(key, "false", configPath, false, CancellationToken.None)).ShouldBe(0, output.ToString());
            parent[segments[^1]].ShouldBeOfType<JsonObject>()["Settings"].ShouldBeOfType<JsonObject>()["enabled"] = false;
            await AssertPersistedAsync();
            output.GetStringBuilder().Clear();
            (await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation).ExecuteGetAsync(
                key, configPath, false, CancellationToken.None)).ShouldBe(0, output.ToString());
            output.ToString().Trim().ShouldBe("false");
            File.Exists(configPath).ShouldBe(fileOnly);

            var sample = parent[segments[^1]].ShouldBeOfType<JsonObject>();
            foreach (var (suffix, raw) in new[]
            {
                ("items[0].name", "updated"),
                ("Settings.added", "{\"nested\":[]}"),
                ("Settings.enabled", "null"),
                ("newParent.child", "true")
            })
            {
                output.GetStringBuilder().Clear();
                (await commands.ExecuteSetAsync(prefix + "." + suffix, raw,
                    configPath, false, CancellationToken.None)).ShouldBe(0, output.ToString());
                switch (suffix)
                {
                    case "items[0].name":
                        sample["items"].ShouldBeOfType<JsonArray>()[0].ShouldBeOfType<JsonObject>()["name"] = "updated";
                        break;
                    case "Settings.added":
                        sample["Settings"].ShouldBeOfType<JsonObject>()["added"] = JsonNode.Parse(raw);
                        break;
                    case "Settings.enabled":
                        sample["Settings"].ShouldBeOfType<JsonObject>()["enabled"] = null;
                        break;
                    case "newParent.child":
                        sample["newParent"] = JsonNode.Parse("{\"child\":true}");
                        break;
                }
                await AssertPersistedAsync();
            }
            var beforeJson = File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : null;
            output.GetStringBuilder().Clear();
            var invalid = prefix + ".items[4].name";
            (await commands.ExecuteSetAsync(invalid, "rejected", configPath, false, CancellationToken.None)).ShouldBe(1);
            output.ToString().ShouldContain(invalid);
            await AssertPersistedAsync();
            (File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : null).ShouldBe(beforeJson);

            if (!fileOnly)
            {
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={storePath}"))
                {
                    await connection.OpenAsync();
                    using var checkpoint = connection.CreateCommand();
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                    using var result = await checkpoint.ExecuteReaderAsync();
                    (await result.ReadAsync()).ShouldBeTrue();
                    result.GetInt32(0).ShouldBe(0);
                }
                ConfigStoreBootstrap.ReleaseConnections(storePath);
                var freshHome = Path.Combine(directory, "fresh");
                Directory.CreateDirectory(freshHome);
                var freshConfig = Path.Combine(freshHome, "config.json");
                var freshStore = ConfigStoreBootstrap.ResolveStorePath(freshConfig, new FileSystem());
                try
                {
                    File.Copy(storePath, freshStore);
                    output.GetStringBuilder().Clear();
                    (await new ConfigCommands(new ConfigPathResolver(), CliTestConfiguration.Mutation).ExecuteGetAsync(prefix + ".newParent.child",
                        freshConfig, false, CancellationToken.None)).ShouldBe(0, output.ToString());
                    output.ToString().Trim().ShouldBe("true");
                    File.Exists(freshConfig).ShouldBeFalse();
                    File.Exists(configPath).ShouldBeFalse();
                }
                finally
                {
                    ConfigStoreBootstrap.ReleaseConnections(freshStore);
                }
            }

            async Task AssertPersistedAsync()
            {
                if (fileOnly)
                {
                    JsonNode.DeepEquals(JsonNode.Parse(await File.ReadAllTextAsync(configPath)), expected).ShouldBeTrue();
                    File.Exists(storePath).ShouldBeFalse();
                    return;
                }
                File.Exists(configPath).ShouldBeFalse();
                var entries = await new SqliteConfigStore($"Data Source={storePath}").ReadEntriesAsync();
                var expectedEntries = ConfigDocumentFlattener.Flatten(expected);
                entries.Keys.Order(StringComparer.Ordinal).ShouldBe(expectedEntries.Keys.Order(StringComparer.Ordinal));
                foreach (var (path, entry) in expectedEntries)
                    entries[path].ShouldBe(entry);
            }
        }
        finally
        {
            AnsiConsole.Console = originalConsole;
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
