using System.Collections.Concurrent;
using System.Text.Json;
using BotNexus.Agent.Core.ExtensionPoints.ToolResults;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Agent.Providers.Core.Models;

using BotNexus.Skills.Security;
using BotNexus.Skills.Telemetry;
using System.IO.Abstractions;

namespace BotNexus.Skills;

/// <summary>
/// Agent-facing tool for listing and loading skills at runtime.
/// Re-discovers skills on each call to pick up filesystem changes.
/// </summary>
public sealed class SkillTool(
    string? globalSkillsDir,
    string? agentSkillsDir,
    string? workspaceSkillsDir,
    SkillsConfig? config,
    ISkillUsageTelemetry? telemetry = null,
    string? pluginRootDir = null) : IAgentTool, IContextReplacementAwareTool
{
    private readonly IFileSystem _fileSystem = new FileSystem();
    private readonly ConcurrentDictionary<string, SkillLoadCommit> _contextLoaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _evictedLoads = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _loadGate = new();
    private readonly Dictionary<long, SkillLoadCommit> _pendingLoads = [];
    private long _loadVersion;
    private long _contextGeneration;
    private long _nextLoadId;

    /// <summary>Creates a SkillTool with a static skill list (for testing).</summary>
    internal SkillTool(IReadOnlyList<SkillDefinition> allSkills, SkillsConfig? config, ISkillUsageTelemetry? telemetry = null)
        : this(null, null, null, config, telemetry)
    {
        _staticSkills = allSkills;
    }

    /// <summary>Creates a SkillTool with a static skill list and an injected filesystem (for testing view_file).</summary>
    internal SkillTool(IReadOnlyList<SkillDefinition> allSkills, SkillsConfig? config, IFileSystem fileSystem, ISkillUsageTelemetry? telemetry = null)
        : this(null, null, null, config, telemetry)
    {
        _staticSkills = allSkills;
        _fileSystem = fileSystem;
    }

    internal SkillTool(
        string? globalSkillsDir,
        string? agentSkillsDir,
        string? workspaceSkillsDir,
        SkillsConfig? config,
        IFileSystem fileSystem)
        : this(globalSkillsDir, agentSkillsDir, workspaceSkillsDir, config)
    {
        _fileSystem = fileSystem;
    }

    // Support sub-directories whose files are exposed as load-on-demand linked context.
    private static readonly HashSet<string> AllowedLinkedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "references", "templates", "scripts", "assets"
    };

    private const int MaxLinkedFileBytes = 262_144; // 256 KB - keep single-file loads context-safe

    private readonly IReadOnlyList<SkillDefinition>? _staticSkills;

    private IReadOnlyList<SkillDefinition> DiscoverSkills(
        IReadOnlyCollection<string>? skillNames = null,
        bool installationLocksHeld = false,
        CancellationToken cancellationToken = default,
        Func<string, bool>? installationPathLocked = null,
        bool includeLinkedFiles = true)
        => _staticSkills ?? SkillDiscovery.DiscoverCore(
            globalSkillsDir,
            agentSkillsDir,
            workspaceSkillsDir,
            _fileSystem,
            trustMode: config?.TrustMode ?? SkillTrustMode.Disabled,
            // Plugin skills join at the global/shared tier (#2684). Resolved on every call for the
            // same reason the directories are re-scanned: a plugin installed mid-session must
            // become visible without a restart.
            pluginSkillsDirs: PluginSkillRootResolver.Resolve(pluginRootDir, _fileSystem),
            // #3355: scoped operator acknowledgements let a skill that legitimately shells out load.
            securityAcknowledgements: config?.SecurityAcknowledgements,
            allowSymlinkedSkills: config?.AllowSymlinkedSkills ?? false,
            protectionsEnabled: config?.ProtectionsEnabled ?? false,
            skillNames: skillNames,
            installationLocksHeld: installationLocksHeld,
            cancellationToken: cancellationToken,
            installationPathLocked: installationPathLocked,
            includeLinkedFiles: includeLinkedFiles);

    /// <summary>
    /// Returns fresh definitions for commands; omit support-file navigation when only listing
    /// names, descriptions and loaded state. This never bypasses enabled protections.
    /// </summary>
    public IReadOnlyList<SkillDefinition> GetDiscoveredSkills(bool includeLinkedFiles = true)
        => DiscoverSkills(includeLinkedFiles: includeLinkedFiles);

    public string Name => "skills";
    public string Label => "Skill Manager";

    /// <summary>Content source classification for turn-taint accumulation (#2519). Skill content is authored and reviewed in-repo/on-disk by the operator.</summary>
    public string ContentSource => ToolContentSource.Local;

    public Tool Definition => new(
        Name,
        "List available skills and load them into context. Use when you need domain-specific knowledge.",
        JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "action": {
                  "type": "string",
                  "enum": ["list", "load", "view_file"],
                  "description": "Action: 'list' shows available skills and their descriptions, 'load' activates a skill and lists its linked support files, 'view_file' loads a single linked support file without injecting the whole skill."
                },
                "skillName": {
                  "type": "string",
                  "description": "Skill name to load or view a file from (required for 'load' and 'view_file' actions)."
                },
                "filePath": {
                  "type": "string",
                  "description": "Relative path (within the skill directory) of the linked support file to view (required for 'view_file'). Must live under references/, templates/, scripts/, or assets/."
                }
              },
              "required": ["action"]
            }
            """).RootElement.Clone());

    /// <summary>Gets the set of skill names explicitly loaded during this session.</summary>
    public IReadOnlySet<string> SessionLoadedSkills => _contextLoaded.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
    public SkillsConfig? Config => config;
    public (string? Global, string? Agent, string? Workspace) DiscoveryPaths
        => (globalSkillsDir, agentSkillsDir, workspaceSkillsDir);

    /// <inheritdoc />
    public void OnContextReplaced()
    {
        lock (_loadGate)
        {
            foreach (var skillName in _contextLoaded.Keys)
                _evictedLoads.TryAdd(skillName, 0);
            _contextLoaded.Clear();
            _pendingLoads.Clear();
            _contextGeneration++;
            _loadVersion++;
        }
    }

    public bool TryUnload(string skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
            return false;

        lock (_loadGate)
        {
            var removed = _contextLoaded.TryRemove(skillName, out _);
            foreach (var pending in _pendingLoads.Values
                         .Where(load => string.Equals(load.Skill.Name, skillName, StringComparison.OrdinalIgnoreCase)).ToArray())
                removed |= _pendingLoads.Remove(pending.Id);
            if (removed)
                _loadVersion++;
            return removed;
        }
    }

    public Task<IReadOnlyDictionary<string, object?>> PrepareArgumentsAsync(
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(arguments);
    }

    public async Task<AgentToolResult> ExecuteAsync(
        string toolCallId,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default,
        AgentToolUpdateCallback? onUpdate = null)
    {
        var action = ReadString(arguments, "action") ?? "list";
        return action.ToLowerInvariant() switch
        {
            "list" => await ListSkillsAsync(cancellationToken).ConfigureAwait(false),
            "load" => await LoadSkillAsync(arguments, cancellationToken).ConfigureAwait(false),
            "view_file" => await ViewFileAsync(arguments, cancellationToken).ConfigureAwait(false),
            _ => TextResult($"Unknown action: {action}")
        };
    }

    private async Task<AgentToolResult> ListSkillsAsync(CancellationToken cancellationToken)
    {
        var currentSkills = DiscoverSkills(cancellationToken: cancellationToken, includeLinkedFiles: false);
        var resolution = SkillResolver.Resolve(currentSkills, config, explicitlyLoaded: _contextLoaded.Keys.ToList());

        var lines = new List<string>();
        if (resolution.Loaded.Count > 0)
        {
            lines.Add("## Loaded Skills");
            foreach (var s in resolution.Loaded)
            {
                lines.Add($"- **{s.Name}**: {s.Description}");
                lines.Add($"  Path: {s.SourcePath}");
            }
            lines.Add("");
        }

        if (resolution.Available.Count > 0)
        {
            lines.Add("## Available Skills (not loaded)");
            lines.Add("Use `skills` tool with action `load` and the skill name to activate.");
            foreach (var s in resolution.Available)
            {
                lines.Add($"- **{s.Name}**: {s.Description}");
                if (!string.IsNullOrEmpty(s.SourcePath))
                    lines.Add($"  Path: {s.SourcePath}");
            }
            lines.Add("");
        }

        if (lines.Count == 0)
            lines.Add("No skills available.");

        // Record a view for every surfaced skill so telemetry reflects listing activity (#1833).
        foreach (var s in resolution.Loaded.Concat(resolution.Available))
            await RecordAsync(t => t.RecordViewAsync(s.Name, cancellationToken)).ConfigureAwait(false);

        return TextResult(string.Join("\n", lines));
    }

    private async Task<AgentToolResult> LoadSkillAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var skillName = ReadString(arguments, "skillName");
        if (string.IsNullOrWhiteSpace(skillName))
            return TextResult("Error: skillName is required for load action.");

        if (config is not null && !config.Enabled)
            return TextResult("Skills are disabled for this agent.");

        // Retain work only for this invocation. Contention may add budget participants, but
        // must not repeatedly security-scan the requested installation and all earlier names.
        var scannedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discoveredSkills = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        long generation;
        lock (_loadGate)
            generation = _contextGeneration;
        var discoveryGeneration = generation;
        while (true)
        {
            long version;
            HashSet<string> relevantNames;
            lock (_loadGate)
            {
                if (discoveryGeneration != _contextGeneration)
                {
                    scannedNames.Clear();
                    discoveredSkills.Clear();
                    discoveryGeneration = _contextGeneration;
                }
                version = _loadVersion;
                relevantNames = _contextLoaded.Keys.Concat(_pendingLoads.Values.Select(load => load.Skill.Name))
                    .Concat(config?.AutoLoad ?? []).Append(skillName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            var missingNames = relevantNames.Where(name => !scannedNames.Contains(name)).ToArray();
            if (missingNames.Length > 0)
            {
                foreach (var skill in DiscoverSkills(missingNames, cancellationToken: cancellationToken))
                    discoveredSkills[skill.Name] = skill;
                scannedNames.UnionWith(missingNames);
            }
            var currentSkills = discoveredSkills.Values.Where(skill => relevantNames.Contains(skill.Name)).ToList();
            cancellationToken.ThrowIfCancellationRequested();
            var requestedSkill = currentSkills.FirstOrDefault(skill => string.Equals(skill.Name, skillName, StringComparison.OrdinalIgnoreCase));
            var payload = requestedSkill is null ? string.Empty : RenderSkill(requestedSkill);
            var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
            SkillLoadOutcome outcome;
            lock (_loadGate)
            {
                if (version != _loadVersion)
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                outcome = ReserveSkillLoad(skillName, currentSkills, payload, fingerprint, generation);
            }

            // Enlist outside the load gate: direct calls accept immediately, and a timed-out
            // execution may already be abandoned. Both callbacks take the gate themselves.
            if (outcome.Commit is { } commit)
                ToolExecutionScope.RegisterResult(commit);

            if (outcome.SkillName is { } recordedName)
            {
                if (outcome.Suppressed)
                    await RecordAsync(t => t.RecordSuppressedLoadAsync(recordedName, cancellationToken)).ConfigureAwait(false);
                else
                {
                    await RecordAsync(t => t.RecordUseAsync(recordedName, cancellationToken)).ConfigureAwait(false);
                    if (outcome.Reloaded)
                        await RecordAsync(t => t.RecordContextReloadAsync(recordedName, cancellationToken)).ConfigureAwait(false);
                }
            }
            return outcome.Result;
        }
    }

    private sealed record SkillLoadOutcome(
        AgentToolResult Result, string? SkillName = null, bool Suppressed = false,
        bool Reloaded = false, SkillLoadCommit? Commit = null);

    private SkillLoadOutcome ReserveSkillLoad(
        string skillName, IReadOnlyList<SkillDefinition> currentSkills, string payload,
        string fingerprint, long generation)
    {
        var skill = currentSkills.FirstOrDefault(s => string.Equals(s.Name, skillName, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
            return new(TextResult($"Skill '{skillName}' not found. Use action 'list' to see available skills."));

        if (_contextLoaded.TryGetValue(skill.Name, out var loaded)
            && string.Equals(loaded.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return new(TextResult($"Skill '{skill.Name}' is already loaded in the current context."), skill.Name, Suppressed: true);
        }

        // Delegate access checks to the resolver - it handles deny, allow, and limits. Include
        // skills already loaded in the current context so the next load is measured against real
        // usage. Put them first so discovery order cannot let a new request displace prior usage.
        var occupiedLoads = _contextLoaded.Values.Concat(_pendingLoads.Values).ToList();
        var occupiedNames = occupiedLoads.Select(load => load.Skill.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var requestedSkills = occupiedNames.Append(skill.Name).ToList();
        // Charge other occupied names from retained results: a refreshed definition can
        // exceed the limit and be skipped, incorrectly dropping its existing reservation.
        // Keep the requested definition fresh for authorization and replacement budgeting.
        var loadOrder = currentSkills
            .Where(candidate => !occupiedNames.Contains(candidate.Name)
                || string.Equals(candidate.Name, skill.Name, StringComparison.OrdinalIgnoreCase))
            .Concat(occupiedLoads.Select(load => load.Skill))
            .GroupBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(candidate => candidate.Content.Length)
                ?? throw new InvalidOperationException("A skill budget group cannot be empty."))
            .OrderByDescending(candidate => occupiedNames.Contains(candidate.Name)
                && !string.Equals(candidate.Name, skill.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var resolution = SkillResolver.Resolve(loadOrder, config, explicitlyLoaded: requestedSkills);
        if (resolution.Denied.Any(s => string.Equals(s.Name, skillName, StringComparison.OrdinalIgnoreCase)))
            return new(TextResult($"Skill '{skillName}' is not available for this agent."));

        if (!resolution.Loaded.Any(s => string.Equals(s.Name, skillName, StringComparison.OrdinalIgnoreCase)))
        {
            var rejection = resolution.Rejections.FirstOrDefault(r =>
                string.Equals(r.Skill.Name, skillName, StringComparison.OrdinalIgnoreCase));
            return new(TextResult(rejection is null
                ? $"Skill '{skillName}' cannot be loaded."
                : RenderBudgetRejection(rejection)));
        }

        if (generation != _contextGeneration)
            return new(TextResult(payload), skill.Name);

        var commit = new SkillLoadCommit(this, ++_nextLoadId, generation, skill, fingerprint);
        _pendingLoads.Add(commit.Id, commit);
        _loadVersion++;
        return new(TextResult(payload), skill.Name, Reloaded: _evictedLoads.ContainsKey(skill.Name), Commit: commit);
    }

    private sealed class SkillLoadCommit(
        SkillTool owner, long id, long generation, SkillDefinition skill, string fingerprint) : IToolResultCommit
    {
        internal long Id { get; } = id;
        internal long Generation { get; } = generation;
        internal SkillDefinition Skill { get; } = skill;
        internal string Fingerprint { get; } = fingerprint;

        public void Accept() => owner.CompleteSkillLoad(this, accepted: true);
        public void Abandon() => owner.CompleteSkillLoad(this, accepted: false);
    }

    private void CompleteSkillLoad(SkillLoadCommit commit, bool accepted)
    {
        lock (_loadGate)
        {
            if (!_pendingLoads.Remove(commit.Id))
                return;

            if (accepted && commit.Generation == _contextGeneration
                && (!_contextLoaded.TryGetValue(commit.Skill.Name, out var current) || current.Id < commit.Id))
            {
                _contextLoaded[commit.Skill.Name] = commit;
                _evictedLoads.TryRemove(commit.Skill.Name, out _);
            }
            _loadVersion++;
        }
    }

    private static string RenderSkill(SkillDefinition skill) => $"""
        ## Skill: {skill.Name}
        **Path:** {skill.SourcePath}
        **Resolved from:** {DescribeRoot(skill.Source)} skill root

        Resolve scripts and support files against this directory - skills live under more than
        one root and the shared root is not always the right one (#3712).

        {skill.Content}
        {RenderLinkedFiles(skill)}
        """;

    /// <summary>
    /// Names the discovery tier a skill was resolved from (#3712). The bare path alone is not
    /// enough: with four roots in play, an agent that sees only a directory cannot tell whether
    /// the skill is shared or agent-local, and hard-codes the shared root for a local skill -
    /// producing a "not recognized as the name of a script file" error that names the wrong
    /// problem. Naming the tier makes the correct root visible at point of use.
    /// </summary>
    private static string DescribeRoot(SkillSource source)
        => source switch
        {
            SkillSource.Plugin => "Plugin",
            SkillSource.Global => "Global",
            SkillSource.Agent => "Agent",
            SkillSource.Workspace => "Workspace",
            _ => source.ToString()
        };

    /// <summary>
    /// Renders the "Linked files" listing grouped by support directory plus a usage hint
    /// pointing at the <c>view_file</c> action. Returns an empty string when the skill has
    /// no bundled support files so plain skills render unchanged.
    /// </summary>
    private static string RenderBudgetRejection(SkillLoadRejection rejection)
    {
        var reason = rejection.Reason switch
        {
            SkillLoadRejectionReason.CountLimit => "count_limit",
            SkillLoadRejectionReason.ContentLimit => "content_limit",
            _ => throw new ArgumentOutOfRangeException(nameof(rejection))
        };
        var skill = rejection.Skill;
        var recovery = skill.LinkedFiles.Count == 0
            ? "No authorized linked support files were discovered for bounded recovery."
            : $"""
              Authorized bounded recovery:
              **Path:** {skill.SourcePath}
              **Resolved from:** {DescribeRoot(skill.Source)} skill root
              {RenderLinkedFiles(skill).TrimStart()}
              """;

        return $"""
            Skill '{skill.Name}' cannot be loaded because its configured skill budget was exceeded.
            reason={reason}; configured={rejection.ConfiguredLimit}; current={rejection.Current}; requested={rejection.Requested}
            {recovery}
            """;
    }

    private static string RenderLinkedFiles(SkillDefinition skill)
    {
        if (skill.LinkedFiles.Count == 0)
            return string.Empty;

        var lines = new List<string> { string.Empty, "### Linked files" };

        foreach (var group in skill.LinkedFiles
                     .GroupBy(f => f.Directory, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            lines.Add($"- **{group.Key}/**");
            foreach (var file in group.OrderBy(f => f.RelativePath, StringComparer.Ordinal))
                lines.Add($"  - `{file.RelativePath}` ({file.SizeBytes} bytes)");
        }

        lines.Add(string.Empty);
        lines.Add($"Use the `skills` tool with action `view_file`, `skillName: {skill.Name}`, and the linked `filePath` to load an individual support file on demand (the whole skill directory is not injected).");

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Loads a single linked support file from a skill without injecting the entire skill
    /// directory. Filesystem and linked-directory restrictions apply only when protections are enabled.
    /// </summary>
    private async Task<AgentToolResult> ViewFileAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await ViewFileCoreAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return TextResult($"Error: skill installation could not be validated: {ex.Message}");
        }
    }

    private async Task<AgentToolResult> ViewFileCoreAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        var skillName = ReadString(arguments, "skillName");
        if (string.IsNullOrWhiteSpace(skillName))
            return TextResult("Error: skillName is required for view_file action.");
        if (!SkillParser.IsValidName(skillName.ToLowerInvariant()))
            return TextResult("Error: invalid skillName. Use a valid skill name, not a filesystem path.");

        var relPath = ReadString(arguments, "filePath");
        if (string.IsNullOrWhiteSpace(relPath))
            return TextResult("Error: filePath is required for view_file action.");

        if (config is not null && !config.Enabled)
            return TextResult("Skills are disabled for this agent.");

        var paths = SkillInstallationLocks.CandidatePaths(
            new[] { globalSkillsDir, agentSkillsDir, workspaceSkillsDir }
                .Concat(PluginSkillRootResolver.Resolve(pluginRootDir, _fileSystem)), skillName);
        if (_staticSkills is not null)
            paths = paths.Concat(_staticSkills
                .Where(skill => string.Equals(skill.Name, skillName, StringComparison.OrdinalIgnoreCase))
                .Select(skill => skill.SourcePath));
        var rejectedInstallations = new List<string>();
        using var installationLock = await SkillInstallationLocks.AcquireAsync(
            paths, _fileSystem, cancellationToken,
            (path, exception) => rejectedInstallations.Add($"Skipped skill installation '{path}': {exception.Message}")).ConfigureAwait(false);
        var currentSkills = DiscoverSkills([skillName], installationLocksHeld: true,
            cancellationToken: cancellationToken, installationPathLocked: installationLock.CanAccess,
            includeLinkedFiles: false);
        var skill = currentSkills.FirstOrDefault(s => string.Equals(s.Name, skillName, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
            return rejectedInstallations.Count == 0
                ? TextResult($"Skill '{skillName}' not found. Use action 'list' to see available skills.")
                : TextResult($"Error: skill installation could not be validated.\n{string.Join("\n", rejectedInstallations)}");
        if (_staticSkills is not null && !installationLock.CanAccess(skill.SourcePath))
            return TextResult("Error: skill installation could not be validated.");

        // Access checks: a denied skill's files must not be readable either.
        var resolution = SkillResolver.Resolve(currentSkills, config, explicitlyLoaded: [skill.Name]);
        if (resolution.Denied.Any(s => string.Equals(s.Name, skillName, StringComparison.OrdinalIgnoreCase)))
            return TextResult($"Skill '{skillName}' is not available for this agent.");

        if (config?.ProtectionsEnabled is true && !IsAllowedLinkedPath(relPath, out var reason))
            return TextResult($"Error: {reason}");

        var candidatePath = Path.Combine(skill.SourcePath, relPath);

        var targetPath = candidatePath;
        if (config?.ProtectionsEnabled is true)
        {
            // Static/cached discovery does not authorize a subsequently linked installation.
            try
            {
                if (_staticSkills is not null)
                    SkillInstallationValidator.CollectFiles(skill.SourcePath, _fileSystem, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return TextResult($"Error: skill installation could not be validated: {ex.Message}");
            }

            if (!SkillPathValidator.TryValidate(candidatePath, SkillPath.CreateRoot(skill.SourcePath, _fileSystem), _fileSystem, out var validated, out var symlinkError))
                return TextResult($"Error: {symlinkError}");

            targetPath = validated.Value;
        }

        if (!_fileSystem.File.Exists(targetPath))
            return TextResult($"Linked file '{relPath}' not found in skill '{skill.Name}'.");

        var info = _fileSystem.FileInfo.New(targetPath);
        if (config?.ProtectionsEnabled is true && info.Length > MaxLinkedFileBytes)
            return TextResult($"Linked file '{relPath}' is too large to load ({info.Length} bytes; limit {MaxLinkedFileBytes}).");

        var content = _fileSystem.File.ReadAllText(targetPath);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = relPath.Replace('\\', '/');
        installationLock.Dispose();

        // Viewing a support file counts as a view of the owning skill (#1833).
        await RecordAsync(t => t.RecordViewAsync(skill.Name, cancellationToken)).ConfigureAwait(false);

        var warnings = rejectedInstallations.Count == 0 ? string.Empty : $"\n{string.Join("\n", rejectedInstallations)}";
        return TextResult($"""
            ## Skill file: {skill.Name}/{normalized}
            **Path:** {targetPath}

            {content}{warnings}
            """);
    }

    /// <summary>
    /// Runs a best-effort telemetry recording action. Telemetry is an observability side-channel:
    /// a failure to record must never break skill listing/loading, so any exception (including a
    /// transient SQLite lock) is swallowed. No-ops when no telemetry sink is configured.
    /// </summary>
    private async Task RecordAsync(Func<ISkillUsageTelemetry, Task> record)
    {
        if (telemetry is null)
            return;

        try
        {
            await record(telemetry).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort: telemetry must not affect the skill tool's result.
        }
    }

    /// <summary>
    /// Validates a relative linked-file path: no absolute paths, no parent-directory traversal,
    /// and the file must live under one of the allowed support directories.
    /// </summary>
    private static bool IsAllowedLinkedPath(string relPath, out string reason)
    {
        reason = string.Empty;

        var normalized = relPath.Replace('\\', '/').TrimStart('/');

        if (Path.IsPathRooted(normalized) || normalized.Contains("../") || normalized.Contains("..\\") || normalized == "..")
        {
            reason = "Path traversal is not permitted in filePath.";
            return false;
        }

        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !AllowedLinkedDirs.Contains(parts[0]))
        {
            reason = $"Linked files must be under one of: {string.Join(", ", AllowedLinkedDirs)}/. Got: '{relPath}'.";
            return false;
        }

        return true;
    }

    private static string? ReadString(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
            JsonElement el => el.ToString(),
            _ => value.ToString()
        };
    }

    private static AgentToolResult TextResult(string text)
        => new([new AgentToolContent(AgentToolContentType.Text, text)]);
}
