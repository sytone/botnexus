using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Configuration.Writers;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Tests;

public sealed class LegacyInlineInstructionsMigrationTests
{
    [Fact]
    public async Task StartAsync_ExportsBothLegacyFieldsBeforeRemovingThem_AndIsIdempotent()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        await fs.File.WriteAllTextAsync(configPath,
            """{"agents":{"example":{"systemContext":"first\nline","systemPrompt":"second"}}}""");
        var home = new BotNexusHome(fs, root);
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs), new FileAgentWorkspaceManager(home, fs), fs,
            NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StartAsync(CancellationToken.None);

        var config = JsonNode.Parse(await fs.File.ReadAllTextAsync(configPath));
        config?["agents"]?["example"]?["systemContext"].ShouldBeNull();
        config?["agents"]?["example"]?["systemPrompt"].ShouldBeNull();
        var exports = fs.Directory.GetFiles(Path.Combine(home.AgentsPath, "example", "workspace"), "legacy-system-context-*.txt");
        exports.Length.ShouldBe(2);
        var contents = exports.Select(fs.File.ReadAllText).ToArray();
        contents.ShouldContain("first\nline");
        contents.ShouldContain("second");
    }

    [Fact]
    public async Task StartAsync_WhenExportConflicts_PreservesSourceAndExistingFile()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string original = """{"agents":{"example":{"systemContext":"keep me"}}}""";
        await fs.File.WriteAllTextAsync(configPath, original);
        var home = new BotNexusHome(fs, root);
        var manager = new FileAgentWorkspaceManager(home, fs);
        var workspace = manager.GetWorkspacePath("example");
        fs.Directory.CreateDirectory(workspace);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("keep me"))).ToLowerInvariant();
        var existing = Path.Combine(workspace, $"legacy-system-context-{hash}.txt");
        await fs.File.WriteAllTextAsync(existing, "do not replace");
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs), manager, fs, NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);

        (await fs.File.ReadAllTextAsync(configPath)).ShouldBe(original);
        (await fs.File.ReadAllTextAsync(existing)).ShouldBe("do not replace");
    }

    [Fact]
    public async Task StartAsync_WhenExportCannotBeCreated_PreservesSource()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string original = """{"agents":{"../escape":{"systemContext":"keep me"}}}""";
        await fs.File.WriteAllTextAsync(configPath, original);
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs),
            new FileAgentWorkspaceManager(new BotNexusHome(fs, root), fs), fs,
            NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);

        (await fs.File.ReadAllTextAsync(configPath)).ShouldBe(original);
    }

    [Fact]
    public async Task StartAsync_WithNoInstructions_DoesNotCreateWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string original = """{"agents":{"example":{"systemContext":"  ","systemPrompt":null}}}""";
        await fs.File.WriteAllTextAsync(configPath, original);
        var home = new BotNexusHome(fs, root);
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs), new FileAgentWorkspaceManager(home, fs), fs,
            NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);

        var config = JsonNode.Parse(await fs.File.ReadAllTextAsync(configPath));
        config?["agents"]?["example"]?["systemContext"].ShouldBeNull();
        config?["agents"]?["example"]?["systemPrompt"].ShouldBeNull();
        fs.Directory.Exists(Path.Combine(home.AgentsPath, "example")).ShouldBeFalse();
    }

    [Fact]
    public async Task StartAsync_WithMalformedConfiguration_LeavesItUnchanged()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        const string original = "{invalid";
        await fs.File.WriteAllTextAsync(configPath, original);
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs),
            new FileAgentWorkspaceManager(new BotNexusHome(fs, root), fs), fs,
            NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);

        (await fs.File.ReadAllTextAsync(configPath)).ShouldBe(original);
    }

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

    [Fact]
    public async Task StartAsync_ExportsDefaultsEvenWithoutNamedAgents()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fs = new MockFileSystem();
        fs.Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "config.json");
        await fs.File.WriteAllTextAsync(configPath, """{"agents":{"defaults":{"systemContext":"shared","model":"test"}}}""");
        var home = new BotNexusHome(fs, root);
        var service = new LegacyInlineInstructionsMigration(
            new PlatformConfigWriter(configPath, fs), new FileAgentWorkspaceManager(home, fs), fs,
            NullLogger<LegacyInlineInstructionsMigration>.Instance);

        await service.StartAsync(CancellationToken.None);

        var exports = fs.Directory.GetFiles(Path.Combine(home.AgentsPath, "defaults", "workspace"), "legacy-system-context-*.txt");
        fs.File.ReadAllText(exports.ShouldHaveSingleItem()).ShouldBe("shared");
    }
}
