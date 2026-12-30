using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Writers;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// Physical config-store coverage for the legacy inline-instruction migration: the SQLite store
/// stays the authority whether the JSON projection is absent, corrupt or conflicting.
/// </summary>
public sealed class LegacyInlineInstructionsMigrationStoreTests
{
    [Theory]
    [InlineData("absent")]
    [InlineData("corrupt")]
    [InlineData("conflicting")]
    public async Task StartAsync_UsesStoreAuthorityRegardlessOfProjection(string projection)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        var storePath = Path.Combine(root, ConfigStoreBootstrap.StoreFileName);
        try
        {
            await ConfigStoreBootstrap.PopulateAsync(storePath,
                JsonNode.Parse("""{"agents":{"example":{"systemContext":"store text","model":"test"}}}""")!.AsObject());
            if (projection != "absent")
                await File.WriteAllTextAsync(configPath, projection == "corrupt"
                    ? "{invalid"
                    : """{"agents":{"example":{"systemContext":"projection text"}}}""");

            var fs = new FileSystem();
            var service = new LegacyInlineInstructionsMigration(
                ConfigWriterFactory.Create(configPath, fs),
                new FileAgentWorkspaceManager(new BotNexusHome(fs, root), fs), fs,
                NullLogger<LegacyInlineInstructionsMigration>.Instance);
            await service.StartAsync(CancellationToken.None);

            var entries = await new SqliteConfigStore($"Data Source={storePath}").ReadEntriesAsync();
            entries.ShouldNotContainKey("agents.example.systemContext");
            entries.ShouldContainKey("agents.example.model");
            var exports = Directory.GetFiles(Path.Combine(root, "agents", "example", "workspace"), "legacy-system-context-*.txt");
            (await File.ReadAllTextAsync(exports.ShouldHaveSingleItem())).ShouldBe("store text");
            if (projection == "absent")
                File.Exists(configPath).ShouldBeFalse();
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
            Directory.Delete(root, recursive: true);
        }
    }
}
