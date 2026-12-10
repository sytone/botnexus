using BotNexus.Agent.Core.Tools;
using BotNexus.Skills.Telemetry;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Skills;

/// <summary>
/// Contributes the session-scoped <see cref="SkillManagerTool"/> when
/// <see cref="SkillsConfig.AllowSkillCreation"/> is enabled.
/// The write tool is contributed alongside the existing <see cref="SkillTool"/>
/// (contributed by <see cref="SkillsToolContributor"/>).
/// </summary>
public sealed class SkillManagerToolContributor(ISkillUsageTelemetry? telemetry = null, BotNexusHome? home = null) : IAgentToolContributor
{
    /// <inheritdoc />
    public Task<AgentToolContribution> ContributeAsync(
        AgentToolContributionContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var config = SkillsConfigResolver.Resolve(context.Descriptor) ?? new SkillsConfig();

        // Only contribute the write tool when creation is explicitly enabled
        if (!config.Enabled || !config.AllowSkillCreation)
            return Task.FromResult(new AgentToolContribution(Array.Empty<IAgentTool>()));

        var platformHome = home ?? new BotNexusHome();
        var agentSkillsDir = Path.Combine(platformHome.AgentsPath, context.Descriptor.AgentId.Value, "skills");
        var workspaceSkillsDir = Path.Combine(context.WorkspacePath, "skills");
        // Shared (all-agent) skills live at ~/.botnexus/skills. Writes there require AllowSharedSkillManagement.
        var globalSkillsDir = Path.Combine(platformHome.RootPath, "skills");

        IReadOnlyList<IAgentTool> tools =
        [
            new SkillManagerTool(agentSkillsDir, workspaceSkillsDir, globalSkillsDir, config, fileSystem: null, telemetry: telemetry, createdBy: context.Descriptor.AgentId.Value)
        ];

        return Task.FromResult(new AgentToolContribution(tools));
    }
}
