using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

public sealed class SkillsGuidanceSectionTests
{
    private static ContextResolutionContext DefaultContext => new() { WorkspaceDir = "C:/workspace" };

    private static ContextResolutionContext ContextWithSkillTools => new()
    {
        WorkspaceDir = "C:/workspace",
        AvailableTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "skills", "read", "write" }
    };

    private static ContextResolutionContext ContextWithSkillManageTool => new()
    {
        WorkspaceDir = "C:/workspace",
        AvailableTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "skill_manage", "read" }
    };

    private static ContextResolutionContext ContextWithoutSkillTools => new()
    {
        WorkspaceDir = "C:/workspace",
        AvailableTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "read", "write", "shell" }
    };

    [Fact]
    public void SectionId_IsSkillsGuidance()
    {
        SkillsGuidanceSection.Id.ShouldBe("skills-guidance");
    }

    [Fact]
    public void SectionOrder_Is55()
    {
        SkillsGuidanceSection.SectionOrder.ShouldBe(55);
    }

    [Fact]
    public void Create_ReturnsLambdaPromptSection()
    {
        var section = new SkillsGuidanceSection();

        section.ShouldNotBeNull();
        section.ShouldBeOfType<SkillsGuidanceSection>();
    }

    [Fact]
    public void Create_SectionHasCorrectOrder()
    {
        var section = new SkillsGuidanceSection();

        section.Order.ShouldBe(55);
    }

    [Fact]
    public void Create_SectionHasCorrectId()
    {
        var section = new SkillsGuidanceSection();

        section.SectionId.ShouldBe("skills-guidance");
    }

    [Fact]
    public void ShouldInclude_WhenSkillsToolAvailable_ReturnsTrue()
    {
        var section = new SkillsGuidanceSection();

        section.ShouldInclude(ContextWithSkillTools).ShouldBeTrue();
    }

    [Fact]
    public void ShouldInclude_WhenSkillManageToolAvailable_ReturnsTrue()
    {
        var section = new SkillsGuidanceSection();

        section.ShouldInclude(ContextWithSkillManageTool).ShouldBeTrue();
    }

    [Fact]
    public void ShouldInclude_WhenNoSkillToolsAvailable_ReturnsFalse()
    {
        var section = new SkillsGuidanceSection();

        section.ShouldInclude(ContextWithoutSkillTools).ShouldBeFalse();
    }

    [Fact]
    public void ShouldInclude_WhenNoToolsAtAll_ReturnsFalse()
    {
        var section = new SkillsGuidanceSection();

        section.ShouldInclude(DefaultContext).ShouldBeFalse();
    }

    [Fact]
    public void Build_ReturnsNonEmptyLines()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldNotBeEmpty();
        lines.Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void Build_StartsWithLoadGuidance()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines[0].ShouldContain("skills", Case.Insensitive);
    }

    [Fact]
    public void Create_HasXmlTag()
    {
        var section = new SkillsGuidanceSection();

        section.XmlTag.ShouldBe("skills");
    }

    [Fact]
    public void Build_ContainsMandatoryLoadGuidance()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldContain(l => l.Contains("load", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ContainsProactiveCreateGuidance()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldContain(l => l.Contains("create", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_RequiresLoadingPartiallyRelevantSkills()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);
        var text = string.Join("\n", lines);

        // Mandatory-load language (Hermes pattern): even partially-relevant skills MUST be loaded.
        text.ShouldContain("partially", Case.Insensitive);
        text.ShouldContain("MUST", Case.Sensitive);
        lines.ShouldContain(l =>
            l.Contains("partially", StringComparison.OrdinalIgnoreCase)
            && l.Contains("load", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ContainsPatchStaleSkillDirective()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldContain(l =>
            l.Contains("patch", StringComparison.OrdinalIgnoreCase)
            && l.Contains("skill_manage", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ContainsSaveReusableProcedureDirective()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);
        var text = string.Join("\n", lines);

        text.ShouldContain("reusable", Case.Insensitive);
    }

    [Fact]
    public void Build_ContainsUmbrellaPreferenceOverOneOff()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldContain(l =>
            l.Contains("umbrella", StringComparison.OrdinalIgnoreCase)
            && l.Contains("one-off", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ContainsDoNotImproviseDirective()
    {
        var section = new SkillsGuidanceSection();

        var lines = section.Build(ContextWithSkillTools);

        lines.ShouldContain(l => l.Contains("improvise", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OrderIsAfterToolEnforcement()
    {
        SkillsGuidanceSection.SectionOrder.ShouldBeGreaterThan(ToolEnforcementSection.SectionOrder);
    }

    [Fact]
    public void OrderIsAfterShellEfficiency()
    {
        SkillsGuidanceSection.SectionOrder.ShouldBeGreaterThan(ShellEfficiencySection.SectionOrder);
    }
}
