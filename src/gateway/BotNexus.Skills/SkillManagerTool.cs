using System.Text.Json;
using BotNexus.Agent.Core.Tools;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Skills.Security;
using BotNexus.Skills.Telemetry;
using System.IO.Abstractions;

namespace BotNexus.Skills;

/// <summary>
/// Agent-facing tool for creating, editing, patching, deleting, and managing supporting files
/// for skills at runtime. Permission gates, scanning and filesystem boundaries apply only when
/// <see cref="SkillsConfig.ProtectionsEnabled"/> is enabled. Shared writes use the "shared" scope.
/// </summary>
public sealed class SkillManagerTool(
    string? agentSkillsDir,
    string? workspaceSkillsDir,
    string? globalSkillsDir,
    SkillsConfig config,
    IFileSystem? fileSystem = null,
    ISkillUsageTelemetry? telemetry = null,
    string? createdBy = null) : IAgentTool
{
    private readonly IFileSystem _fs = fileSystem ?? new FileSystem();

    /// <summary>
    /// Convenience overload for callers that do not manage shared (global) skills.
    /// Equivalent to passing a null global skills directory; shared scope is then unavailable.
    /// </summary>
    public SkillManagerTool(string? agentSkillsDir, string? workspaceSkillsDir, SkillsConfig config, IFileSystem? fileSystem = null)
        : this(agentSkillsDir, workspaceSkillsDir, globalSkillsDir: null, config, fileSystem)
    {
    }

    // Allowed sub-directories for write_file / remove_file supporting files
    private static readonly HashSet<string> AllowedSupportingDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "references", "templates", "scripts", "assets"
    };

    private const long MaxSkillFileBytes = 524_288; // 512 KB
    private const int MaxSupportingFileBytes = 1_048_576; // 1 MB

    public string Name => "skill_manage";
    public string Label => "Skill Manager (Write)";

    /// <summary>Content source classification for turn-taint accumulation (#2519). Returns locally generated skill-management confirmations.</summary>
    public string ContentSource => ToolContentSource.Local;

    public Tool Definition => new(
        Name,
        "Create, edit, patch, and delete skills and their supporting files. Create a skill when a complex task succeeded, errors were overcome, a user-corrected approach worked, a non-trivial workflow was discovered, or the user asks to remember a procedure. Update a skill when its instructions are stale, wrong, or missing pitfalls. Prefer patch over a full edit. A good skill has trigger conditions, numbered steps, exact commands, pitfalls, and verification steps; put reusable content in support files under references/, templates/, scripts/, or assets/. Avoid one-off PR/issue/session-artifact skills. Ask before creating or deleting skills in the foreground unless the user explicitly requested it. Only available when skill management is enabled for this agent.",
        JsonDocument.Parse("""
            {
              "type": "object",
              "properties": {
                "action": {
                  "type": "string",
                  "enum": ["create", "edit", "patch", "delete", "write_file", "remove_file"],
                  "description": "Action to perform: 'create' - create a new skill (create when a complex task succeeded, errors were overcome, a user-corrected approach worked, a non-trivial workflow was discovered, or the user asks to remember a procedure; ask first unless explicitly requested); 'edit' - full rewrite of SKILL.md (prefer 'patch' instead); 'patch' - targeted find-replace within a skill file, preferred over 'edit' for updates when instructions are stale, wrong, or missing pitfalls; 'delete' - remove a skill (ask first unless explicitly requested); 'write_file' - write a supporting file under references/, templates/, scripts/, or assets/ for reusable content; 'remove_file' - delete a supporting file. A good skill has trigger conditions, numbered steps, exact commands, pitfalls, and verification steps; avoid one-off PR/issue/session-artifact skills."
                },
                "name": {
                  "type": "string",
                  "description": "Skill name (required for all actions). Must be lowercase alphanumeric + hyphens, max 64 chars."
                },
                "scope": {
                  "type": "string",
                  "enum": ["agent", "workspace", "shared"],
                  "description": "Where to manage the skill: 'agent' - this agent's private skills; 'workspace' - the current workspace; 'shared' - the global all-agent skills directory (requires AllowSharedSkillManagement only when protections are enabled). Omitting this argument resolves to workspace, which is the default. Existing skills are matched across all scopes regardless of this value."
                },
                "content": {
                  "type": "string",
                  "description": "Full SKILL.md content including YAML frontmatter (required for create and edit)."
                },
                "oldText": {
                  "type": "string",
                  "description": "Exact text to find (required for patch)."
                },
                "newText": {
                  "type": "string",
                  "description": "Replacement text (required for patch)."
                },
                "filePath": {
                  "type": "string",
                  "description": "Relative path within the skill directory for patch, write_file, and remove_file. Defaults to SKILL.md for patch."
                },
                "replaceAll": {
                  "type": "boolean",
                  "description": "Replace all occurrences in patch (default: false, replaces first occurrence only)."
                }
              },
              "required": ["action", "name"]
            }
            """).RootElement.Clone());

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
        cancellationToken.ThrowIfCancellationRequested();

        if (config.ProtectionsEnabled && !config.AllowSkillCreation)
            return Error("Skill management is not enabled for this agent.");

        var action = ReadString(arguments, "action") ?? string.Empty;
        var name = ReadString(arguments, "name") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(name))
            return Error("'name' is required.");

        if (!SkillParser.IsValidName(name))
            return Error($"Invalid skill name '{name}'. Must be lowercase alphanumeric + hyphens, no leading/trailing/consecutive hyphens, max 64 chars.");

        if (!TryResolveScope(arguments, out var scope, out var scopeError))
            return Error(scopeError);

        try
        {
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            using var installationLock = await SkillInstallationLocks.AcquireAsync(
                SkillInstallationLocks.CandidatePaths([agentSkillsDir, workspaceSkillsDir, globalSkillsDir], name),
                _fs, cancellationToken,
                (path, error) => rejected.Add($"Skipped unsafe skill candidate '{path}': {error.Message}")).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var result = action.ToLowerInvariant() switch
            {
                "create" => CreateSkill(name, scope, arguments, installationLock, cancellationToken),
                "edit" => EditSkill(name, arguments, installationLock, cancellationToken),
                "patch" => PatchSkill(name, arguments, installationLock, cancellationToken),
                "delete" => DeleteSkill(name, installationLock, cancellationToken),
                "write_file" => WriteFile(name, arguments, installationLock, cancellationToken),
                "remove_file" => RemoveFile(name, arguments, installationLock, cancellationToken),
                _ => Error($"Unknown action: '{action}'. Valid: create, edit, patch, delete, write_file, remove_file.")
            };
            return rejected.Count == 0 ? result
                : Ok(string.Concat(result.Content.Select(content => content.Value)) + "\n" + string.Join("\n", rejected));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Error($"Skill operation failed: {ex.Message}");
        }
    }

    // ──────────────────────────── create ────────────────────────────────────

    private AgentToolResult CreateSkill(string name, SkillSource scope, IReadOnlyDictionary<string, object?> arguments,
        SkillInstallationLocks.Lease installationLock, CancellationToken cancellationToken)
    {
        var content = ReadString(arguments, "content");
        if (string.IsNullOrWhiteSpace(content))
            return Error("'content' is required for create.");

        var targetDir = ResolveWriteRoot(scope);
        if (targetDir is null)
            return Error("No writable skill directory is configured for this agent.");

        // Shared scope is gated; surface a clear error before touching the filesystem.
        if (config.ProtectionsEnabled && scope == SkillSource.Global && !config.AllowSharedSkillManagement)
            return Error(SharedGateMessage());

        var skillDir = Path.Combine(targetDir, name);
        var skillMdPath = Path.Combine(skillDir, "SKILL.md");

        if (!installationLock.CanAccess(skillDir))
            return Error("The target skill installation could not be locked safely.");

        if (_fs.Directory.Exists(skillDir))
            return Error($"Skill '{name}' already exists at '{skillDir}'. Use 'edit' to update it.");

        if (config.ProtectionsEnabled && content.Length > MaxSkillFileBytes)
            return Error($"SKILL.md content exceeds maximum size of {MaxSkillFileBytes / 1024} KB.");

        // Validate parseable + required fields before writing
        var parsed = SkillParser.Parse(name, content, skillDir, scope);
        if (string.IsNullOrWhiteSpace(parsed.Description))
            return Error("SKILL.md frontmatter must include a non-empty 'description' field.");

        if (!string.Equals(parsed.Name, name, StringComparison.Ordinal))
            return Error($"Frontmatter 'name' field ('{parsed.Name}') must match the skill directory name '{name}'.");

        // Security scan post-write - roll back on critical finding
        var scan = MutateAndScan(skillDir, () =>
        {
            _fs.Directory.CreateDirectory(skillDir);
            cancellationToken.ThrowIfCancellationRequested();
            _fs.File.WriteAllText(skillMdPath, content);
        }, () => _fs.Directory.Delete(skillDir, recursive: true), cancellationToken);
        if (scan is { Critical: > 0 })
        {
            _fs.Directory.Delete(skillDir, recursive: true);
            return Error($"Skill creation blocked: security scan found {scan.Critical} critical finding(s). Rolled back.\n{FormatFindings(scan)}");
        }

        // Stamp provenance so a later curator can identify agent-created skills (#1833).
        installationLock.Dispose();
        RecordTelemetry(t => t.RecordCreatedAsync(name, createdBy ?? "unknown", cancellationToken), cancellationToken);

        return Ok($"Skill '{name}' created at '{skillDir}'.\n{FormatScanStatus(scan)}");
    }

    // ──────────────────────────── edit ──────────────────────────────────────

    private AgentToolResult EditSkill(string name, IReadOnlyDictionary<string, object?> arguments,
        SkillInstallationLocks.Lease installationLock, CancellationToken cancellationToken)
    {
        var content = ReadString(arguments, "content");
        if (string.IsNullOrWhiteSpace(content))
            return Error("'content' is required for edit.");

        var skillDir = FindSkillDir(name, installationLock, out var source);
        if (skillDir is null)
            return Error($"Skill '{name}' not found in any configured skill directory.");

        if (CheckSourceWritable(source) is { } gate)
            return gate;

        var skillMdPath = Path.Combine(skillDir, "SKILL.md");

        if (config.ProtectionsEnabled && content.Length > MaxSkillFileBytes)
            return Error($"SKILL.md content exceeds maximum size of {MaxSkillFileBytes / 1024} KB.");

        var parsed = SkillParser.Parse(name, content, skillDir, source);
        if (string.IsNullOrWhiteSpace(parsed.Description))
            return Error("SKILL.md frontmatter must include a non-empty 'description' field.");

        if (!string.Equals(parsed.Name, name, StringComparison.Ordinal))
            return Error($"Frontmatter 'name' field ('{parsed.Name}') must match the skill directory name '{name}'.");

        // Read backup before overwrite
        var backup = _fs.File.Exists(skillMdPath) ? _fs.File.ReadAllText(skillMdPath) : null;

        void RestoreBackup()
        {
            if (backup is not null)
                _fs.File.WriteAllText(skillMdPath, backup);
            else
                _fs.File.Delete(skillMdPath);
        }

        var scan = MutateAndScan(skillDir, () => _fs.File.WriteAllText(skillMdPath, content),
            RestoreBackup, cancellationToken);
        if (scan is { Critical: > 0 })
        {
            RestoreBackup();
            return Error($"Skill edit blocked: security scan found {scan.Critical} critical finding(s). Rolled back.\n{FormatFindings(scan)}");
        }

        // A full-body edit is a mutation; count it toward the skill's patch telemetry (#1833).
        installationLock.Dispose();
        RecordTelemetry(t => t.RecordPatchAsync(name, cancellationToken), cancellationToken);

        return Ok($"Skill '{name}' updated at '{skillDir}'.\n{FormatScanStatus(scan)}");
    }

    // ──────────────────────────── patch ─────────────────────────────────────

    private AgentToolResult PatchSkill(string name, IReadOnlyDictionary<string, object?> arguments,
        SkillInstallationLocks.Lease installationLock, CancellationToken cancellationToken)
    {
        var oldText = ReadString(arguments, "oldText");
        var newText = ReadString(arguments, "newText");

        if (oldText is null)
            return Error("'oldText' is required for patch.");
        if (newText is null)
            return Error("'newText' is required for patch.");

        var skillDir = FindSkillDir(name, installationLock, out var source);
        if (skillDir is null)
            return Error($"Skill '{name}' not found in any configured skill directory.");

        if (CheckSourceWritable(source) is { } gate)
            return gate;

        var relPath = ReadString(arguments, "filePath") ?? "SKILL.md";
        if (config.ProtectionsEnabled && !IsAllowedFilePath(relPath, out var reason))
            return Error(reason);

        if (!TryResolveFilePath(skillDir, relPath, out var targetPath, out var symlinkError))
            return Error(symlinkError ?? "Skill path validation failed.");

        if (!_fs.File.Exists(targetPath))
            return Error($"File '{relPath}' not found in skill '{name}'.");

        var current = _fs.File.ReadAllText(targetPath);
        cancellationToken.ThrowIfCancellationRequested();

        if (!current.Contains(oldText, StringComparison.Ordinal))
            return Error($"'oldText' not found in '{relPath}'. No changes made.");

        var replaceAll = ReadBool(arguments, "replaceAll") ?? false;
        var updated = replaceAll
            ? current.Replace(oldText, newText, StringComparison.Ordinal)
            : ReplaceFirst(current, oldText, newText);

        // If patching SKILL.md, validate frontmatter still intact
        if (string.Equals(relPath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            var parsed = SkillParser.Parse(name, updated, skillDir, source);
            if (string.IsNullOrWhiteSpace(parsed.Description))
                return Error("Patch would remove the required 'description' frontmatter field. Rejected.");
        }

        var backup = current;
        // Security scan
        var scan = MutateAndScan(skillDir, () => _fs.File.WriteAllText(targetPath, updated),
            () => _fs.File.WriteAllText(targetPath, backup), cancellationToken);
        if (scan is { Critical: > 0 })
        {
            _fs.File.WriteAllText(targetPath, backup);
            return Error($"Patch blocked: security scan found {scan.Critical} critical finding(s). Rolled back.\n{FormatFindings(scan)}");
        }

        // Count the patch toward the skill's telemetry (#1833).
        installationLock.Dispose();
        RecordTelemetry(t => t.RecordPatchAsync(name, cancellationToken), cancellationToken);

        var occurrences = replaceAll ? CountOccurrences(current, oldText) : 1;
        return Ok($"Patched '{relPath}' in skill '{name}' ({occurrences} replacement(s)).\n{FormatScanStatus(scan)}");
    }

    // ──────────────────────────── delete ────────────────────────────────────

    private AgentToolResult DeleteSkill(string name, SkillInstallationLocks.Lease installationLock,
        CancellationToken cancellationToken)
    {
        if (config.ProtectionsEnabled && !config.AllowSkillDeletion)
            return Error("Skill deletion is not enabled for this agent (AllowSkillDeletion = false).");

        // Removing a linked installation must remove the link, never its repository target.
        var skillDir = FindSkillDir(name, installationLock, out var source, resolveRoot: false);
        if (skillDir is null)
            return Error($"Skill '{name}' not found.");

        if (CheckSourceWritable(source) is { } gate)
            return gate;

        cancellationToken.ThrowIfCancellationRequested();
        _fs.Directory.Delete(skillDir, recursive: true);
        return Ok($"Skill '{name}' deleted from '{skillDir}'.");
    }

    // ──────────────────────────── write_file ────────────────────────────────

    private AgentToolResult WriteFile(string name, IReadOnlyDictionary<string, object?> arguments,
        SkillInstallationLocks.Lease installationLock, CancellationToken cancellationToken)
    {
        var relPath = ReadString(arguments, "filePath");
        if (string.IsNullOrWhiteSpace(relPath))
            return Error("'filePath' is required for write_file.");

        if (string.Equals(relPath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            return Error("Use 'create' or 'edit' to modify SKILL.md, not 'write_file'.");

        if (config.ProtectionsEnabled && !IsAllowedFilePath(relPath, out var reason))
            return Error(reason);

        var content = ReadString(arguments, "content") ?? string.Empty;

        if (config.ProtectionsEnabled && content.Length > MaxSupportingFileBytes)
            return Error($"File content exceeds maximum size of {MaxSupportingFileBytes / 1024} KB.");

        var skillDir = FindSkillDir(name, installationLock, out var source);
        if (skillDir is null)
        {
            // Skill must exist before writing supporting files
            return Error($"Skill '{name}' not found. Create the skill first with 'create'.");
        }

        if (CheckSourceWritable(source) is { } gate)
            return gate;

        if (!TryResolveFilePath(skillDir, relPath, out var targetPath, out var writeSymlinkError))
            return Error(writeSymlinkError ?? "Skill path validation failed.");

        var backup = _fs.File.Exists(targetPath) ? _fs.File.ReadAllText(targetPath) : null;
        void RestoreBackup()
        {
            if (backup is null)
                _fs.File.Delete(targetPath);
            else
                _fs.File.WriteAllText(targetPath, backup);
        }

        var scan = MutateAndScan(skillDir, () =>
        {
            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir))
            {
                _fs.Directory.CreateDirectory(targetDir);
                cancellationToken.ThrowIfCancellationRequested();
            }
            _fs.File.WriteAllText(targetPath, content);
        }, RestoreBackup, cancellationToken);
        if (scan is { Critical: > 0 })
        {
            RestoreBackup();
            return Error($"File write blocked: security scan found {scan.Critical} critical finding(s). Rolled back.\n{FormatFindings(scan)}");
        }

        // Writing a support file is a mutation of the skill; count it as a patch (#1833).
        installationLock.Dispose();
        RecordTelemetry(t => t.RecordPatchAsync(name, cancellationToken), cancellationToken);

        return Ok($"Wrote '{relPath}' in skill '{name}'.\n{FormatScanStatus(scan)}");
    }

    // ──────────────────────────── remove_file ───────────────────────────────

    private AgentToolResult RemoveFile(string name, IReadOnlyDictionary<string, object?> arguments,
        SkillInstallationLocks.Lease installationLock, CancellationToken cancellationToken)
    {
        if (config.ProtectionsEnabled && !config.AllowSkillDeletion)
            return Error("Skill deletion is not enabled for this agent (AllowSkillDeletion = false).");

        var relPath = ReadString(arguments, "filePath");
        if (string.IsNullOrWhiteSpace(relPath))
            return Error("'filePath' is required for remove_file.");

        if (string.Equals(relPath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            return Error("SKILL.md cannot be removed with 'remove_file'. Use 'delete' to remove the entire skill.");

        if (config.ProtectionsEnabled && !IsAllowedFilePath(relPath, out var reason))
            return Error(reason);

        var skillDir = FindSkillDir(name, installationLock, out var source);
        if (skillDir is null)
            return Error($"Skill '{name}' not found.");

        if (CheckSourceWritable(source) is { } gate)
            return gate;

        if (!TryResolveFilePath(skillDir, relPath, out var targetPath, out var removeSymlinkError))
            return Error(removeSymlinkError ?? "Skill path validation failed.");

        if (!_fs.File.Exists(targetPath))
            return Error($"File '{relPath}' not found in skill '{name}'.");

        cancellationToken.ThrowIfCancellationRequested();
        _fs.File.Delete(targetPath);
        return Ok($"Removed '{relPath}' from skill '{name}'.");
    }

    // ──────────────────────────── helpers ───────────────────────────────────

    private ScanSummary? MutateAndScan(
        string skillDir, Action mutate, Action rollback, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            mutate();
            cancellationToken.ThrowIfCancellationRequested();
            var scan = ScanSkill(skillDir);
            cancellationToken.ThrowIfCancellationRequested();
            return scan;
        }
        catch (OperationCanceledException)
        {
            // Rollback stays under the installation lease and deliberately ignores cancellation.
            rollback();
            throw;
        }
    }

    private ScanSummary? ScanSkill(string skillDir)
        => config.ProtectionsEnabled
            ? SkillSecurityScanner.ScanDirectory(skillDir, fileSystem: _fs, allowSymlinkedSkills: config.AllowSymlinkedSkills)
            : null;

    private static string FormatScanStatus(ScanSummary? scan)
        => scan is null
            ? "Skill protections disabled; security scan not run."
            : $"Security scan: {scan.ScannedFiles} file(s) scanned, {scan.Warn} warning(s).";

    private bool TryResolveFilePath(string skillDir, string relativePath, out string targetPath, out string? error)
    {
        targetPath = _fs.Path.Combine(skillDir, relativePath);
        error = null;
        if (!config.ProtectionsEnabled)
            return true;
        if (!SkillPathValidator.TryValidate(targetPath, SkillPath.CreateRoot(skillDir, _fs), _fs, out var validated, out error))
            return false;
        targetPath = validated.Value;
        return true;
    }

    /// <summary>
    /// Resolves the write-target root for a new skill based on the requested scope.
    /// Workspace and agent scopes are unchanged; shared resolves to the global directory.
    /// Returns null when the requested scope has no configured directory.
    /// </summary>
    private string? ResolveWriteRoot(SkillSource scope) => scope switch
    {
        SkillSource.Global => string.IsNullOrWhiteSpace(globalSkillsDir) ? null : globalSkillsDir,
        SkillSource.Agent => string.IsNullOrWhiteSpace(agentSkillsDir) ? null : agentSkillsDir,
        // Workspace (default): preserve historical behaviour - prefer workspace, fall back to agent.
        _ => !string.IsNullOrWhiteSpace(workspaceSkillsDir) ? workspaceSkillsDir
            : !string.IsNullOrWhiteSpace(agentSkillsDir) ? agentSkillsDir
            : null
    };

    /// <summary>
    /// Maps the optional scope argument to a <see cref="SkillSource"/>. When the argument is
    /// omitted or blank the resolved scope is <see cref="SkillSource.Workspace"/>, which
    /// preserves historical behaviour; this is the single authoritative statement of the default.
    /// Returns false with an error message for an unrecognised scope.
    /// </summary>
    internal static bool TryResolveScope(IReadOnlyDictionary<string, object?> arguments, out SkillSource scope, out string error)
    {
        error = string.Empty;
        var raw = ReadString(arguments, "scope");
        if (string.IsNullOrWhiteSpace(raw))
        {
            // Default preserves historical behaviour: new skills go to workspace (falling back to agent).
            scope = SkillSource.Workspace;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "agent":
                scope = SkillSource.Agent;
                return true;
            case "workspace":
                scope = SkillSource.Workspace;
                return true;
            case "shared":
                scope = SkillSource.Global;
                return true;
            default:
                scope = SkillSource.Agent;
                error = $"Invalid scope '{raw}'. Valid scopes: agent, workspace, shared.";
                return false;
        }
    }

    /// <summary>
    /// Gate-check for mutating an existing skill found at <paramref name="source"/>.
    /// With protections enabled, shared skills require <see cref="SkillsConfig.AllowSharedSkillManagement"/>.
    /// Returns null when the source is writable, or an error result otherwise.
    /// </summary>
    private AgentToolResult? CheckSourceWritable(SkillSource source)
    {
        if (config.ProtectionsEnabled && source == SkillSource.Global && !config.AllowSharedSkillManagement)
            return Error(SharedGateMessage());
        return null;
    }

    /// <summary>
    /// The shared-scope refusal. #3495 acceptance criterion 4: name the config source that was
    /// READ, rather than asserting a value the operator can see is different in their own file.
    /// The original message stated "AllowSharedSkillManagement = false" to operators who had set
    /// it to true everywhere - the value was right and the BINDING was broken, so the message sent
    /// them to re-edit config that was already correct.
    /// </summary>
    private static string SharedGateMessage()
        => "Shared (all-agent) skill management is not enabled: AllowSharedSkillManagement resolved " +
           $"to false from {SkillsJson.ConfigSourceDescription}. Set " +
           "\"allowSharedSkillManagement\": true there (keys bind case-insensitively), or copy the " +
           "skill to the agent or workspace scope first.";

    /// <summary>
    /// Finds the skill directory for the given skill name across workspace, agent, and global sources.
    /// Mirrors SkillDiscovery priority (workspace overrides agent overrides global). Global is included
    /// so shared skills are discoverable; write operations gate Global via AllowSharedSkillManagement.
    /// </summary>
    private string? FindSkillDir(string name, SkillInstallationLocks.Lease installationLock,
        out SkillSource source, bool resolveRoot = true)
    {
        foreach (var (dir, src) in new[] {
            (workspaceSkillsDir, SkillSource.Workspace),
            (agentSkillsDir, SkillSource.Agent),
            (globalSkillsDir, SkillSource.Global) })
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            var candidate = Path.Combine(dir, name);
            if (!installationLock.CanAccess(candidate))
                continue;
            if (_fs.Directory.Exists(candidate) && _fs.File.Exists(Path.Combine(candidate, "SKILL.md")))
            {
                source = src;
                return resolveRoot && config.ProtectionsEnabled && config.AllowSymlinkedSkills
                    ? SkillInstallationValidator.ResolveRoot(candidate, _fs, allowSymlinkedSkills: true)
                    : candidate;
            }
        }

        source = SkillSource.Global;
        return null;
    }

    /// <summary>Validates a relative file path inside a skill directory.</summary>
    private static bool IsAllowedFilePath(string relPath, out string reason)
    {
        reason = string.Empty;

        // Normalize separators
        var normalized = relPath.Replace('\\', '/').TrimStart('/');

        // Block absolute paths and traversal
        if (Path.IsPathRooted(normalized) || normalized.Contains("../") || normalized.Contains("..\\"))
        {
            reason = "Path traversal is not permitted in file paths.";
            return false;
        }

        // SKILL.md is allowed for patch target
        if (string.Equals(normalized, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            return true;

        // Supporting files must be under an allowed sub-directory
        var parts = normalized.Split('/');
        if (parts.Length < 2 || !AllowedSupportingDirs.Contains(parts[0]))
        {
            reason = $"Supporting files must be under one of: {string.Join(", ", AllowedSupportingDirs)}/. Got: '{relPath}'.";
            return false;
        }

        return true;
    }

    private static string ReplaceFirst(string source, string oldText, string newText)
    {
        var index = source.IndexOf(oldText, StringComparison.Ordinal);
        if (index < 0)
            return source;
        return string.Concat(source.AsSpan(0, index), newText, source.AsSpan(index + oldText.Length));
    }

    private static int CountOccurrences(string source, string pattern)
    {
        int count = 0;
        int index = 0;
        while ((index = source.IndexOf(pattern, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += pattern.Length;
        }
        return count;
    }

    private static string FormatFindings(ScanSummary scan)
    {
        if (scan.Findings.Count == 0)
            return string.Empty;

        var lines = scan.Findings
            .Where(f => f.Severity == ScanSeverity.Critical)
            .Select(f => $"  [{f.RuleId}] {f.File}:{f.Line} - {f.Message}")
            .Take(5);

        return "Critical findings:\n" + string.Join("\n", lines);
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

    private static bool? ReadBool(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var value) || value is null) return null;
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            JsonElement el => bool.TryParse(el.ToString(), out var b) ? b : null,
            bool b => b,
            _ => bool.TryParse(value.ToString(), out var parsed) ? parsed : null
        };
    }

    private static AgentToolResult Ok(string text)
        => new([new AgentToolContent(AgentToolContentType.Text, text)]);

    private static AgentToolResult Error(string message)
        => new([new AgentToolContent(AgentToolContentType.Text, $"Error: {message}")]);

    /// <summary>
    /// Best-effort telemetry recording (#1833). Runs the recording action synchronously and swallows
    /// any failure: skill management must never break because the telemetry sink is unavailable or a
    /// transient SQLite lock occurs. No-ops when no telemetry sink is configured.
    /// </summary>
    private void RecordTelemetry(Func<ISkillUsageTelemetry, Task> record, CancellationToken cancellationToken)
    {
        if (telemetry is null || cancellationToken.IsCancellationRequested)
            return;

        try
        {
            record(telemetry).GetAwaiter().GetResult();
        }
        catch
        {
            // Telemetry is an observability side-channel; never surface its failure to the caller.
        }
    }
}
