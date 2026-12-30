using System.IO.Abstractions;
using System.Text.Json.Nodes;
using BotNexus.Cli.Commands;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Integration.Tests;

/// <summary>
/// Doctor agent-workspace reconciliation against a real <c>config.sqlite</c> store, where the
/// effective configuration lives only in SQLite.
/// </summary>
public sealed class PersistentAgentWorkspaceReconcilerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-doctor-agents-" + Guid.NewGuid().ToString("N"));

    public PersistentAgentWorkspaceReconcilerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    /// <summary>
    /// The command must reconcile against effective configuration, not just config.json. A
    /// store-only disabled declaration protects its workspace while a genuinely absent workspace in
    /// the same batch is deleted. The prompt names that effective authority.
    /// </summary>
    [Fact]
    public async Task ExecuteAgentsAsync_StoreOnlyDisabledAgentSurvivesWhileAbsentAgentIsDeleted()
    {
        var disabled = Directory.CreateDirectory(Path.Combine(_root, "agents", "dormant")).FullName;
        var absent = Directory.CreateDirectory(Path.Combine(_root, "agents", "gone")).FullName;
        var configPath = Path.Combine(_root, "config.json");
        var fileSystem = new FileSystem();
        var storePath = ConfigStoreBootstrap.ResolveStorePath(configPath, fileSystem);
        await ConfigStoreBootstrap.PopulateAsync(
            storePath,
            JsonNode.Parse("""{"agents":{"dormant":{"enabled":false}}}""").ShouldBeOfType<JsonObject>());

        string? prompt = null;
        try
        {
            var result = await new DoctorCommand(new DoctorConfigCommand(CliTestConfiguration.Mutation)).ExecuteAgentsAsync(
                _root,
                cleanupOrphans: false,
                interactive: true,
                CancellationToken.None,
                message =>
                {
                    prompt = message;
                    return true;
                });

            result.ShouldBe(0);
            Directory.Exists(disabled).ShouldBeTrue();
            Directory.Exists(absent).ShouldBeFalse();
            var observedPrompt = prompt.ShouldNotBeNull();
            observedPrompt.ShouldContain("effective agent configuration");
            observedPrompt.ShouldNotContain("config.json");
        }
        finally
        {
            ConfigStoreBootstrap.ReleaseConnections(storePath);
        }
    }
}
