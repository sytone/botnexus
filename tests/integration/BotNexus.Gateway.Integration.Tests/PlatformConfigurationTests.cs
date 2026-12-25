using BotNexus.Domain.Primitives;
using System.Diagnostics;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Configuration;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Sessions;
using BotNexus.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed platform composition coverage: the sub-agent memory store is resolved from the
/// configured workspace root on disk and reclaimed with it.
/// </summary>
public sealed class PlatformConfigurationTests
{
    [Fact]
    public async Task AddBotNexusGateway_SubAgentMemoryStoreUsesConfiguredWorkspaceRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "botnexus-subagent-memory-tests", Guid.NewGuid().ToString("N"));
        var homePath = Path.Combine(root, "home");
        var workspaceRoot = Path.Combine(root, "children");
        var childId = AgentId.From("parent--subagent--coder--memory01");
        var fileSystem = new FileSystem();

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IFileSystem>(fileSystem);
            services.AddSingleton(new BotNexusHome(fileSystem, homePath));
            services.Configure<SubAgentOptions>(options => options.WorkspaceRoot = workspaceRoot);
            services.AddBotNexusGateway();

            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IMemoryStoreFactory>();
            var workspaceManager = provider.GetRequiredService<IAgentWorkspaceManager>();
            var store = factory.Create(childId);
            await store.InitializeAsync();

            var childRoot = Path.Combine(workspaceRoot, childId.Value);
            var storePath = Path.Combine(childRoot, "data", "memory.sqlite");
            File.Exists(storePath).ShouldBeTrue();
            Directory.Exists(Path.Combine(homePath, "agents", childId.Value)).ShouldBeFalse(
                "ephemeral child data must be reclaimed with its configurable workspace root");

            await store.DisposeAsync();
            SqlitePoolCleanup.ClearPoolFor(storePath);
            workspaceManager.TryCleanupWorkspace(childId.Value).ShouldBeTrue();
            Directory.Exists(childRoot).ShouldBeFalse();
            File.Exists(storePath).ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
