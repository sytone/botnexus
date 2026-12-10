using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

public sealed class ShellEfficiencySectionTests
{
    private static ContextResolutionContext DefaultContext => new() { WorkspaceDir = "C:/workspace" };

    [Fact]
    public void SectionId_IsShellEfficiency()
    {
        ShellEfficiencySection.Id.ShouldBe("shell-efficiency");
    }

    [Fact]
    public void SectionOrder_Is35()
    {
        ShellEfficiencySection.SectionOrder.ShouldBe(35);
    }

    [Fact]
    public void Create_ReturnsLambdaPromptSection()
    {
        var section = new ShellEfficiencySection();

        section.ShouldNotBeNull();
        section.ShouldBeOfType<ShellEfficiencySection>();
    }

    [Fact]
    public void Create_SectionHasCorrectOrder()
    {
        var section = new ShellEfficiencySection();

        section.Order.ShouldBe(35);
    }

    [Fact]
    public void Create_SectionHasCorrectId()
    {
        var section = new ShellEfficiencySection();

        section.SectionId.ShouldBe("shell-efficiency");
    }

    [Fact]
    public void ShouldInclude_AlwaysReturnsTrue()
    {
        var section = new ShellEfficiencySection();

        section.ShouldInclude(DefaultContext).ShouldBeTrue();
    }

    [Fact]
    public void Build_ReturnsNonEmptyLines()
    {
        var section = new ShellEfficiencySection();

        var lines = section.Build(DefaultContext);

        lines.ShouldNotBeEmpty();
        lines.Count.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void Build_StartsWithScriptGuidance()
    {
        var section = new ShellEfficiencySection();

        var lines = section.Build(DefaultContext);

        lines[0].ShouldContain("script", Case.Insensitive);
    }

    [Fact]
    public void Create_HasXmlTag()
    {
        var section = new ShellEfficiencySection();

        section.XmlTag.ShouldBe("shell");
    }

    [Fact]
    public void Build_ContainsScriptFirstGuidance()
    {
        var section = new ShellEfficiencySection();

        var lines = section.Build(DefaultContext);

        lines.ShouldContain(l => l.Contains("script", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ContainsAntiPatternGuidance()
    {
        var section = new ShellEfficiencySection();

        var lines = section.Build(DefaultContext);

        lines.ShouldContain(l => l.Contains("backtick", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OrderIsAfterToolEnforcement()
    {
        ShellEfficiencySection.SectionOrder.ShouldBeGreaterThan(ToolEnforcementSection.SectionOrder);
    }
}
