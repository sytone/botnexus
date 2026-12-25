using BotNexus.Skills.Security;

namespace BotNexus.Skills;

/// <summary>
/// Effective core skills policy resolved from native agent settings and agent defaults.
/// </summary>
public sealed class SkillsConfig
{
    /// <summary>Whether the skills system is enabled for this agent. Default: true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Opts into skill scanning, trust, permissions, limits, and filesystem boundary checks.
    /// Defaults to false, including for upgraded worlds whose existing policy settings are retained
    /// but remain inactive until this setting is explicitly enabled.
    /// </summary>
    public bool ProtectionsEnabled { get; set; }

    /// <summary>
    /// Allow skill directories or their ancestors to be symbolic links to operator-trusted
    /// repositories when protections are enabled. Defaults to false in protected mode.
    /// With protections disabled, links and paths outside the skill root are not restricted.
    /// </summary>
    public bool AllowSymlinkedSkills { get; set; }

    /// <summary>Skill names to always load for this agent.</summary>
    public List<string>? AutoLoad { get; set; }

    /// <summary>Skill names denied when protections are enabled.</summary>
    public List<string>? Disabled { get; set; }

    /// <summary>Skill allowlist enforced only with protections enabled. Null allows all skills.</summary>
    public List<string>? Allowed { get; set; }

    /// <summary>Maximum simultaneous skills enforced only with protections enabled.</summary>
    public int MaxLoadedSkills { get; set; } = 20;

    /// <summary>Prompt skill-content budget enforced only with protections enabled.</summary>
    public int MaxSkillContentChars { get; set; } = 100_000;

    /// <summary>
    /// Trust verification mode for skill scripts when protections are enabled.
    /// Disabled = no verification (default), Warn = log warning, Enforce = block untrusted.
    /// </summary>
    public SkillTrustMode TrustMode { get; set; } = SkillTrustMode.Disabled;

    // ── SkillManagerTool gates ──────────────────────────────────────────────

    /// <summary>
    /// Allow the agent to create and edit skills via the skill_manage tool.
    /// Defaults to true. Enforced only when protections are enabled.
    /// Set to false to explicitly restrict write access to skills.
    /// </summary>
    public bool AllowSkillCreation { get; set; } = true;

    /// <summary>
    /// Allow the agent to delete skills and remove supporting files via the skill_manage tool.
    /// Defaults to true -- see <see cref="AllowSkillCreation"/> rationale.
    /// Enforced only with protections enabled; requires <see cref="AllowSkillCreation"/> then.
    /// Set to false to explicitly prevent skill deletion.
    /// </summary>
    public bool AllowSkillDeletion { get; set; } = true;

    /// <summary>
    /// Allow the agent to create, edit, and delete SHARED (all-agent) skills under the global
    /// skills directory via the skill_manage tool with scope "shared". Defaults to true so fresh
    /// installations can maintain their shared procedures. Operators can explicitly set false at
    /// agent-default or named-agent scope when protections are enabled. Deleting shared skills then
    /// additionally requires <see cref="AllowSkillDeletion"/>.
    /// </summary>
    public bool AllowSharedSkillManagement { get; set; } = true;

    /// <summary>
    /// Operator-recorded acknowledgements of specific critical security-scan findings (#3355).
    /// Each entry clears exactly one <c>skill + ruleId + relative file path</c> triple, optionally
    /// pinned to a <c>sha256</c> of the reviewed file. This is intentionally NOT a "disable
    /// scanning" switch: with protections enabled, unmatched critical findings still skip the skill.
    /// </summary>
    public List<SkillSecurityAcknowledgement>? SecurityAcknowledgements { get; set; }
}
