
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Hooks;
using BotNexus.Gateway.Abstractions.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Abstractions;

namespace BotNexus.Skills;

/// <summary>
/// Hook handler that discovers and resolves skills, then injects
/// the formatted skills prompt into the system context via the
/// <see cref="BeforePromptBuildEvent"/> pipeline.
/// </summary>
public sealed class SkillContextHookHandler
    : IHookHandler<BeforePromptBuildEvent, BeforePromptBuildResult>
{
    private readonly IAgentWorkspaceManager _workspaceManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<SkillContextHookHandler> _logger;

    /// <summary>Skills load after other hooks.</summary>
    public int Priority => 100;

    public SkillContextHookHandler(
        IAgentWorkspaceManager workspaceManager,
        ILogger<SkillContextHookHandler>? logger = null)
    {
        _workspaceManager = workspaceManager;
        _fileSystem = new FileSystem();
        _logger = logger ?? NullLogger<SkillContextHookHandler>.Instance;
    }

    /// <summary>
    /// Backward-compatible constructor for callers that still pass IAgentRegistry.
    /// The registry parameter is accepted but unused — the descriptor is now
    /// obtained directly from <see cref="BeforePromptBuildEvent.Descriptor"/>.
    /// </summary>
    [System.Obsolete("Use the constructor without IAgentRegistry. The descriptor is now provided via BeforePromptBuildEvent.Descriptor.")]
    public SkillContextHookHandler(
        IAgentWorkspaceManager workspaceManager,
        IAgentRegistry agentRegistry,
        ILogger<SkillContextHookHandler>? logger = null)
        : this(workspaceManager, logger)
    {
    }

    public Task<BeforePromptBuildResult?> HandleAsync(
        BeforePromptBuildEvent hookEvent,
        CancellationToken ct = default)
    {
        var descriptor = hookEvent.Descriptor;
        if (descriptor is null)
            return Task.FromResult<BeforePromptBuildResult?>(null);

        var config = ResolveSkillsConfig(descriptor);
        if (config?.Enabled is false)
            return Task.FromResult<BeforePromptBuildResult?>(null);

        // Skill discovery happens while the prompt is assembled. Carry the hook's authoritative
        // provenance into scanner/discovery logs without relabelling this as a skill invocation.
        // A real invocation is represented separately by DiagnosticTrigger.ToolInvocation and an
        // actual tool-call id at the tool hook boundary.
        using var originScope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["DiagnosticOriginKind"] = hookEvent.Origin.Kind.ToString(),
            ["DiagnosticTrigger"] = hookEvent.Origin.Trigger.ToString(),
            ["AgentId"] = hookEvent.Origin.AgentId.Value,
            ["ConversationId"] = hookEvent.Origin.ConversationId is { } conversationId
                ? conversationId.Value
                : null,
            ["SessionId"] = hookEvent.Origin.SessionId?.Value,
            ["RunId"] = hookEvent.Origin.RunId?.Value,
            ["ToolCallId"] = hookEvent.Origin.ToolCallId,
            ["Channel"] = hookEvent.Origin.Channel,
            ["TraceId"] = hookEvent.Origin.TraceId,
            ["SpanId"] = hookEvent.Origin.SpanId,
            ["CorrelationId"] = hookEvent.Origin.CorrelationId,
            ["DiagnosticSource"] = hookEvent.Origin.SourceComponent,
            ["DiagnosticCategory"] = hookEvent.Origin.Category
        });

        var workspacePath = _workspaceManager.GetWorkspacePath(hookEvent.AgentId.Value);

        var botnexusHome = Path.Combine(ResolveUserHomePath(), ".botnexus");

        var globalSkillsDir = Path.Combine(botnexusHome, "skills");
        var agentSkillsDir = Path.Combine(botnexusHome, "agents", hookEvent.AgentId.Value, "skills");
        var workspaceSkillsDir = Path.Combine(workspacePath, "skills");

        // Plugin-shipped skills join at the global/shared tier (#2684). Resolution is driven by the
        // installed-plugin record, so a directory that was never installed contributes nothing.
        var pluginSkillsDirs = PluginSkillRootResolver.Resolve(
            Path.Combine(botnexusHome, PluginSkillRootResolver.PluginRootDirectoryName),
            _fileSystem);

        var allSkills = SkillDiscovery.Discover(
            globalSkillsDir,
            agentSkillsDir,
            workspaceSkillsDir,
            _fileSystem,
            _logger,
            pluginSkillsDirs: pluginSkillsDirs,
            // #3355: the operator's scoped acknowledgements travel with the same per-agent config
            // that already gates the skills system, so remediation is config-driven and auditable.
            securityAcknowledgements: config?.SecurityAcknowledgements,
            allowSymlinkedSkills: config?.AllowSymlinkedSkills ?? false);

        if (allSkills.Count == 0)
            return Task.FromResult<BeforePromptBuildResult?>(null);

        var resolution = SkillResolver.Resolve(allSkills, config);
        if (resolution.Loaded.Count == 0 && resolution.Available.Count == 0)
            return Task.FromResult<BeforePromptBuildResult?>(null);

        var prompt = SkillContextBuilder.Build(resolution.Loaded, resolution.Available);
        if (string.IsNullOrWhiteSpace(prompt))
            return Task.FromResult<BeforePromptBuildResult?>(null);

        return Task.FromResult<BeforePromptBuildResult?>(new BeforePromptBuildResult
        {
            AppendSystemContext = prompt
        });
    }

    /// <summary>
    /// Binds through the extension's single JSON seam so camelCase operator config binds (#3495).
    /// </summary>
    private static SkillsConfig? ResolveSkillsConfig(AgentDescriptor descriptor)
        => SkillsConfigResolver.Resolve(descriptor);

    private static string ResolveUserHomePath()
    {
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(userProfile))
            return userProfile;

        var specialFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(specialFolder))
            return specialFolder;

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
            return home;

        return AppContext.BaseDirectory;
    }
}
