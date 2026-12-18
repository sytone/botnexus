using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Tests.Agents;

public sealed class PromptSectionWiringTests
{
    private static string BuildFullPrompt(string? model = null, IReadOnlyList<string>? tools = null)
    {
        return SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "test-workspace"),
            ToolNames = tools ?? ["read", "write", "shell", "skills", "skill_manage"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "test-agent",
                Channel = "signalr",
                Model = model
            }
        });
    }

    [Fact]
    public void ToolEnforcementSection_AppearsInFullPrompt()
    {
        var prompt = BuildFullPrompt();

        prompt.ShouldContain("<tool_use>");
        prompt.ShouldContain("</tool_use>");
        prompt.ShouldContain("MUST use your tools");
    }

    [Fact]
    public void ToolEnforcementSection_IncludesCrossAgentFabricationTripwire()
    {
        var prompt = BuildFullPrompt();

        // Guards the cross-agent relay trip-wire: relaying what another agent "said"/"confirmed"
        // with no matching tool result in-turn is the fabrication failure mode this line prevents.
        prompt.ShouldContain("Never report what another agent, service, or person");
        prompt.ShouldContain("agent_converse");
    }

    [Fact]
    public void ToolEnforcementSection_IncludesTodoBoundaryGuidance()
    {
        var prompt = BuildFullPrompt();

        // Guards the todo boundary guidance (#2071): the todo tool is the agent's own
        // per-conversation execution checklist for its work loop, and the guidance stays generic
        // -- it must NOT name any particular external task/work-tracking system.
        prompt.ShouldContain("per-conversation execution checklist");
        prompt.ShouldContain("loop or set of loops");
        prompt.ShouldContain("not a durable or user-facing system of record");
        prompt.ShouldNotContain("TaskNexus");
    }

    [Fact]
    public void ShellEfficiencySection_AppearsInFullPrompt()
    {
        var prompt = BuildFullPrompt();

        prompt.ShouldContain("<shell>");
        prompt.ShouldContain("</shell>");
        prompt.ShouldContain("temporary script file");
    }

    [Fact]
    public void SkillsGuidanceSection_AppearsWhenSkillToolsAvailable()
    {
        var prompt = BuildFullPrompt(tools: ["read", "skills", "skill_manage"]);

        prompt.ShouldContain("<skills>");
        prompt.ShouldContain("</skills>");
        prompt.ShouldContain("partially relevant");
    }

    [Fact]
    public void SkillsGuidanceSection_OmittedWhenNoSkillTools()
    {
        var prompt = BuildFullPrompt(tools: ["read", "write", "shell"]);

        prompt.ShouldNotContain("partially relevant");
    }

    [Fact]
    public void SubAgentScopingSection_AppearsWhenSpawnToolAvailable()
    {
        var prompt = BuildFullPrompt(tools: ["read", "spawn_subagent"]);

        prompt.ShouldContain("<subagent_scoping>");
        prompt.ShouldContain("</subagent_scoping>");
        prompt.ShouldContain("Budget by stage, not by feature");
        prompt.ShouldContain("1500");
    }

    [Fact]
    public void SubAgentScopingSection_OmittedWhenSpawnToolAbsent()
    {
        // #2444: an agent with no dispatch capability pays no tokens for scoping advice.
        var prompt = BuildFullPrompt(tools: ["read", "write", "shell"]);

        prompt.ShouldNotContain("<subagent_scoping>");
        prompt.ShouldNotContain("Budget by stage, not by feature");
    }

    [Fact]
    public void SectionOrder_SubAgentScoping_AfterSkillsAndBeforeMemory()
    {
        var prompt = BuildFullPrompt(tools: ["read", "skills", "spawn_subagent"]);

        var skillsIdx = prompt.IndexOf("<skills>", StringComparison.Ordinal);
        var scopingIdx = prompt.IndexOf("<subagent_scoping>", StringComparison.Ordinal);
        var memoryIdx = prompt.IndexOf("<memory>", StringComparison.Ordinal);

        skillsIdx.ShouldBeGreaterThan(-1);
        scopingIdx.ShouldBeGreaterThan(-1);
        memoryIdx.ShouldBeGreaterThan(-1);
        skillsIdx.ShouldBeLessThan(scopingIdx);
        scopingIdx.ShouldBeLessThan(memoryIdx);
    }

    [Fact]
    public void ModelGuidanceSection_AppearsForClaudeModel()
    {
        var prompt = BuildFullPrompt(model: "claude-sonnet-4-20250514");

        prompt.ShouldContain("<model_guidance>");
        prompt.ShouldContain("</model_guidance>");
        prompt.ShouldContain("edit tool over write");
    }

    [Fact]
    public void ModelGuidanceSection_AppearsForGptModel()
    {
        var prompt = BuildFullPrompt(model: "gpt-4.1");

        prompt.ShouldContain("<model_guidance>");
        prompt.ShouldContain("Never answer from memory");
    }

    [Fact]
    public void ModelGuidanceSection_AppearsForGeminiModel()
    {
        var prompt = BuildFullPrompt(model: "gemini-2.5-pro");

        prompt.ShouldContain("<model_guidance>");
        prompt.ShouldContain("absolute paths");
    }

    /// <summary>
    /// #2433 INVERTS this expectation deliberately. It previously asserted the section was OMITTED
    /// for an unrecognised model -- i.e. it PINNED the fail-open, where a model the family switch had
    /// never heard of silently received zero behavioural guidance. The registry's default rung is
    /// mandatory precisely so that state is unreachable, so the correct assertion is the opposite.
    /// </summary>
    [Fact]
    public void ModelGuidanceSection_EmitsTheDefaultRungForUnknownModel()
    {
        var prompt = BuildFullPrompt(model: "some-unknown-model-v1");

        prompt.ShouldContain("<model_guidance>");
        prompt.ShouldContain("Never answer from memory");

        // Non-vacuity: the DEFAULT rung, not somebody else's family rung.
        prompt.ShouldNotContain("edit tool over write");
        prompt.ShouldNotContain("absolute paths");
    }

    [Fact]
    public void ModelGuidanceSection_EmitsTheDefaultRungWhenModelIsNull()
    {
        var prompt = BuildFullPrompt(model: null);

        prompt.ShouldContain("<model_guidance>");
        prompt.ShouldContain("Never answer from memory");
        prompt.ShouldNotContain("edit tool over write");
    }

    [Fact]
    public void CanvasGuidanceSection_AppearsWhenCanvasToolAvailable()
    {
        var prompt = BuildFullPrompt(tools: ["read", "write", "canvas"]);

        prompt.ShouldContain("<canvas>");
        prompt.ShouldContain("</canvas>");
        prompt.ShouldContain("sortable");
    }

    [Fact]
    public void CanvasGuidanceSection_OmittedWhenCanvasToolAbsent()
    {
        // AC#2: an agent without the canvas tool pays no tokens for guidance it cannot act on.
        var prompt = BuildFullPrompt(tools: ["read", "write", "shell"]);

        prompt.ShouldNotContain("<canvas>");
    }

    [Fact]
    public void CanvasGuidanceSection_NamesNonTriggersNotJustTriggers()
    {
        // AC#3: the section must stay a two-sided trigger list. A future edit that reduces it to
        // blanket "prefer the canvas" encouragement produces canvas renders for two-line answers,
        // which is worse than having no guidance at all -- so pin the non-trigger clauses by name.
        var prompt = BuildFullPrompt(tools: ["read", "canvas"]);

        prompt.ShouldContain("Do NOT use the canvas for");
        prompt.ShouldContain("a file is the right surface");
        prompt.ShouldContain("outlive the conversation");
    }

    [Fact]
    public void CanvasGuidanceSection_WarnsThatNonPortalChannelsCannotSeeIt()
    {
        // The canvas renders only in the portal; on Signal/Telegram the reply itself must still
        // carry the substance or the user receives nothing.
        var prompt = BuildFullPrompt(tools: ["read", "canvas"]);

        prompt.ShouldContain("reply must still carry the answer");
    }

    [Fact]
    public void SectionOrder_CanvasGuidance_AfterMessaging()
    {
        // AC#4: the canvas section has a defined PromptOrder slot next to the other
        // output-surface guidance (messaging/voice), not an arbitrary append.
        var prompt = BuildFullPrompt(tools: ["read", "canvas"]);

        var messagingIdx = prompt.IndexOf("<messaging>", StringComparison.Ordinal);
        var canvasIdx = prompt.IndexOf("<canvas>", StringComparison.Ordinal);

        messagingIdx.ShouldBeGreaterThan(-1);
        canvasIdx.ShouldBeGreaterThan(-1);
        messagingIdx.ShouldBeLessThan(canvasIdx);
    }

    [Fact]
    public void SectionOrder_Safety_BeforeToolEnforcement()
    {
        var prompt = BuildFullPrompt();

        var toolEnforcementIdx = prompt.IndexOf("<tool_use>", StringComparison.Ordinal);
        var safetyIdx = prompt.IndexOf("<safety>", StringComparison.Ordinal);

        toolEnforcementIdx.ShouldBeGreaterThan(-1);
        safetyIdx.ShouldBeGreaterThan(-1);
        safetyIdx.ShouldBeLessThan(toolEnforcementIdx);
    }

    [Fact]
    public void SectionOrder_Safety_BeforeShellEfficiency()
    {
        var prompt = BuildFullPrompt();

        var shellIdx = prompt.IndexOf("<shell>", StringComparison.Ordinal);
        var safetyIdx = prompt.IndexOf("<safety>", StringComparison.Ordinal);

        shellIdx.ShouldBeGreaterThan(-1);
        safetyIdx.ShouldBeGreaterThan(-1);
        safetyIdx.ShouldBeLessThan(shellIdx);
    }

    [Fact]
    public void SectionOrder_ModelGuidance_AfterWorkspaceCapability()
    {
        var prompt = BuildFullPrompt(model: "claude-sonnet-4-20250514");

        var workspaceIdx = prompt.IndexOf("<workspace>", StringComparison.Ordinal);
        var modelIdx = prompt.IndexOf("<model_guidance>", StringComparison.Ordinal);

        workspaceIdx.ShouldBeGreaterThan(-1);
        modelIdx.ShouldBeGreaterThan(-1);
        workspaceIdx.ShouldBeLessThan(modelIdx);
    }

    [Fact]
    public void RuntimeLine_WithMobileClientKind_EmitsClientField()
    {
        // Proves the gateway-side ContextRuntimeInfo.ClientKind threads through SystemContextBuilder ->
        // ContextRuntimeInfo -> the runtime line in a full prompt (#1209 AC#4).
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "test-workspace"),
            ToolNames = ["read", "write"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "test-agent",
                Channel = "signalr",
                ClientKind = "mobile"
            }
        });

        prompt.ShouldContain("client=mobile");
    }

    [Fact]
    public void RuntimeLine_WithoutClientKind_OmitsClientField()
    {
        // Back-compat (AC#5): a session with no client kind renders the existing runtime line.
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "test-workspace"),
            ToolNames = ["read", "write"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "test-agent",
                Channel = "signalr"
            }
        });

        prompt.ShouldNotContain("client=");
    }

    [Fact]
    public void RuntimeLine_WithDesktopClientKind_OmitsClientField()
    {
        // Back-compat (AC#5): the default desktop kind is suppressed so desktop prompts are
        // unchanged from before this feature.
        var prompt = SystemContextBuilder.Build(new SystemContextParams
        {
            WorkspaceDir = Path.Combine(Path.GetTempPath(), "test-workspace"),
            ToolNames = ["read", "write"],
            SystemContextMode = SystemContextMode.Full,
            Runtime = new ContextRuntimeInfo
            {
                AgentId = "test-agent",
                Channel = "signalr",
                ClientKind = "desktop"
            }
        });

        prompt.ShouldNotContain("client=");
    }
}
