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
    /// Allow skill directories or their ancestors to be symbolic links to operator-trusted
    /// repositories. Defaults to false. Child paths must still resolve inside the physical skill root.
    /// </summary>
    public bool AllowSymlinkedSkills { get; set; }

    /// <summary>Skill names to always load for this agent.</summary>
    public List<string>? AutoLoad { get; set; }

    /// <summary>Skill names explicitly denied — these are never loaded.</summary>
    public List<string>? Disabled { get; set; }

    /// <summary>Skill names explicitly allowed. Null means all skills are allowed.</summary>
    public List<string>? Allowed { get; set; }

    /// <summary>Maximum number of skills to load simultaneously.</summary>
    public int MaxLoadedSkills { get; set; } = 20;

    /// <summary>Maximum total characters of skill content in the prompt.</summary>
    public int MaxSkillContentChars { get; set; } = 100_000;

    /// <summary>
    /// Trust verification mode for skill scripts.
    /// Disabled = no verification (default), Warn = log warning, Enforce = block untrusted.
    /// </summary>
    public SkillTrustMode TrustMode { get; set; } = SkillTrustMode.Disabled;

    // ── SkillManagerTool gates ──────────────────────────────────────────────

    /// <summary>
    /// Allow the agent to create and edit skills via the skill_manage tool.
    /// Defaults to true when skills are enabled; existing explicit restrictions survive upgrades.
    /// Set to false to explicitly restrict write access to skills.
    /// </summary>
    public bool AllowSkillCreation { get; set; } = true;

    /// <summary>
    /// Allow the agent to delete skills and remove supporting files via the skill_manage tool.
    /// Defaults to true -- see <see cref="AllowSkillCreation"/> rationale.
    /// Requires <see cref="AllowSkillCreation"/> to also be true.
    /// Set to false to explicitly prevent skill deletion.
    /// </summary>
    public bool AllowSkillDeletion { get; set; } = true;

    /// <summary>
    /// Allow the agent to create, edit, and delete SHARED (all-agent) skills under the global
    /// skills directory via the skill_manage tool with scope "shared". Defaults to true so fresh
    /// installations can maintain their shared procedures. Operators can explicitly set false at
    /// agent-default or named-agent scope. Deleting shared skills additionally requires <see cref="AllowSkillDeletion"/>.
    /// </summary>
    public bool AllowSharedSkillManagement { get; set; } = true;

    /// <summary>
    /// Operator-recorded acknowledgements of specific critical security-scan findings (#3355).
    /// Each entry clears exactly one <c>skill + ruleId + relative file path</c> triple, optionally
    /// pinned to a <c>sha256</c> of the reviewed file. This is intentionally NOT a "disable
    /// scanning" switch: any critical finding without a matching entry still skips the skill.
    /// </summary>
    public List<SkillSecurityAcknowledgement>? SecurityAcknowledgements { get; set; }
}
