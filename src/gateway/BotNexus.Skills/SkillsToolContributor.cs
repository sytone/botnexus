using System.IO.Abstractions;
using BotNexus.Agent.Core.Tools;

using BotNexus.Skills.Telemetry;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Skills;

/// <summary>
/// Contributes the session-scoped <see cref="SkillTool"/> without requiring Gateway compile-time references.
/// </summary>
public sealed class SkillsToolContributor : IAgentToolContributor
{
    private readonly ISkillUsageTelemetry? _telemetry;
    private readonly IFileSystem _fileSystem = new FileSystem();
    private readonly BotNexusHome _home;

    /// <summary>Shares the platform's configured home across session tools and prompt seeding.</summary>
    public SkillsToolContributor(ISkillUsageTelemetry? telemetry = null, BotNexusHome? home = null)
    {
        _telemetry = telemetry;
        _home = home ?? new BotNexusHome(_fileSystem);
    }

    internal SkillsToolContributor(string homeDirectory, IFileSystem fileSystem, ISkillUsageTelemetry? telemetry = null)
        : this(telemetry, new BotNexusHome(fileSystem, fileSystem.Path.Combine(homeDirectory, ".botnexus")))
    {
        _fileSystem = fileSystem;
    }
    /// <inheritdoc />
    public Task<AgentToolContribution> ContributeAsync(
        AgentToolContributionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var globalSkillsDir = _fileSystem.Path.Combine(_home.RootPath, "skills");
        var agentSkillsDir = _fileSystem.Path.Combine(_home.AgentsPath, context.Descriptor.AgentId.Value, "skills");
        var workspaceSkillsDir = _fileSystem.Path.Combine(context.WorkspacePath, "skills");
        // Plugin-shipped skills join at the global/shared tier (#2684).
        var pluginRootDir = _fileSystem.Path.Combine(_home.RootPath, PluginSkillRootResolver.PluginRootDirectoryName);
        var config = SkillsConfigResolver.Resolve(context.Descriptor);
        if (config?.Enabled is false)
            return Task.FromResult(new AgentToolContribution([]));

        // Seed core onboarding artifacts without overwriting operator content.
        SkillsSeeder.EnsureGlobalSkillsSeed(globalSkillsDir, _fileSystem);
        SkillsPromptSeeder.EnsureSharedPromptSeed(_fileSystem.Path.Combine(_home.RootPath, "prompts"), _fileSystem);

        // Single implementation; the explicit aliases delegate to it and share its per-session
        // loaded-skill state so all three tool names stay perfectly consistent (#1831).
        var skillTool = new SkillTool(globalSkillsDir, agentSkillsDir, workspaceSkillsDir, config, _telemetry, pluginRootDir);

        IReadOnlyList<IAgentTool> tools =
        [
            skillTool,
            SkillAliasTool.CreateListAlias(skillTool),
            SkillAliasTool.CreateViewAlias(skillTool)
        ];

        return Task.FromResult(new AgentToolContribution(tools));
    }

}
