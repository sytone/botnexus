using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

public sealed class LambdaContextSectionTests
{
    private static ContextResolutionContext DefaultContext => new() { WorkspaceDir = "C:/workspace" };

    [Fact]
    public void Constructor_ThrowsOnNullBuildFunc()
    {
        var ex = Should.Throw<ArgumentNullException>(() =>
            new LambdaContextSection(10, null!));
        ex.ParamName.ShouldBe("buildFunc");
    }

    [Fact]
    public void Order_ReturnsConfiguredValue()
    {
        var section = new LambdaContextSection(42, static _ => ["line"]);

        section.Order.ShouldBe(42);
    }

    [Fact]
    public void SectionId_ReturnsNullByDefault()
    {
        var section = new LambdaContextSection(10, static _ => ["line"]);

        section.SectionId.ShouldBeNull();
    }

    [Fact]
    public void SectionId_ReturnsConfiguredValue()
    {
        var section = new LambdaContextSection(10, static _ => ["line"], sectionId: "my-section");

        section.SectionId.ShouldBe("my-section");
    }

    [Fact]
    public void ShouldInclude_ReturnsTrueWhenNoPredicateProvided()
    {
        var section = new LambdaContextSection(10, static _ => ["line"]);

        section.ShouldInclude(DefaultContext).ShouldBeTrue();
    }

    [Fact]
    public void ShouldInclude_DelegatesToPredicate()
    {
        var section = new LambdaContextSection(
            10,
            static _ => ["line"],
            shouldIncludeFunc: static ctx => ctx.IsMinimal);

        section.ShouldInclude(DefaultContext).ShouldBeFalse();
        section.ShouldInclude(DefaultContext with { IsMinimal = true }).ShouldBeTrue();
    }

    [Fact]
    public void Build_DelegatesToBuildFunc()
    {
        var section = new LambdaContextSection(10, static _ => ["hello", "world"]);

        var lines = section.Build(DefaultContext);

        lines.ShouldBe(new[] { "hello", "world" });
    }

    [Fact]
    public void Build_ReceivesContext()
    {
        var section = new LambdaContextSection(10, ctx => [$"workspace={ctx.WorkspaceDir}"]);

        var lines = section.Build(DefaultContext);

        lines.ShouldBe(new[] { "workspace=C:/workspace" });
    }
}

public sealed class ToolEnforcementSectionTests
{
    private static ContextResolutionContext DefaultContext => new() { WorkspaceDir = "C:/workspace" };

    [Fact]
    public void Create_HasCorrectOrder()
    {
        var section = new ToolEnforcementSection();

        section.Order.ShouldBe(30);
    }

    [Fact]
    public void Create_HasCorrectSectionId()
    {
        var section = new ToolEnforcementSection();

        section.SectionId.ShouldBe("tool-enforcement");
    }

    [Fact]
    public void Create_AlwaysIncluded()
    {
        var section = new ToolEnforcementSection();

        section.ShouldInclude(DefaultContext).ShouldBeTrue();
        section.ShouldInclude(DefaultContext with { IsMinimal = true }).ShouldBeTrue();
    }

    [Fact]
    public void Create_ProducesEnforcementGuidance()
    {
        var section = new ToolEnforcementSection();

        var lines = section.Build(DefaultContext);

        lines.Count.ShouldBeGreaterThan(1);
        lines[0].ShouldContain("MUST use your tools");
        lines.ShouldContain(l => l.Contains("Never simulate"));
        lines.ShouldContain(l => l.Contains("Do not ask for confirmation"));
    }

    // #1468 (Step 4/6 of #1464): couple a todo `done` transition to a same-turn tool result.
    [Fact]
    public void Build_StatesTodoDoneRequiresSameTurnToolResult()
    {
        var lines = new ToolEnforcementSection().Build(DefaultContext);

        lines.ShouldContain(
            l => l.Contains("todo", StringComparison.OrdinalIgnoreCase)
                 && l.Contains("done", StringComparison.OrdinalIgnoreCase)
                 && l.Contains("tool result", StringComparison.OrdinalIgnoreCase),
            "the tool-use enforcement section must couple a todo 'done' transition to a same-turn tool result");
    }

    [Fact]
    public void Build_TodoDoneRuleFramesBareFlipAsFabrication()
    {
        var lines = new ToolEnforcementSection().Build(DefaultContext);

        // The todo coupling must frame a prose-only `done` flip as fabrication, mirroring the #1463 trip-wire.
        lines.ShouldContain(
            l => l.Contains("todo", StringComparison.OrdinalIgnoreCase)
                 && (l.Contains("fabricat", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("prose", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Create_OrderIsBeforeSafety()
    {
        // Safety is at enum value 200; tool enforcement at 32 should always come first
        var section = new ToolEnforcementSection();
        section.Order.ShouldBeLessThan((int)ContextSectionKind.Tools);
    }

    [Fact]
    public void Pipeline_IntegrationTest_ToolEnforcementOrderedCorrectly()
    {
        var pipeline = new ContextPipeline()
            .Add(new StaticSection(100, ["Tools content"]))
            .Add(new ToolEnforcementSection())
            .Add(new StaticSection(200, ["Safety content"]));

        var lines = pipeline.BuildLines(DefaultContext);

        var enforcementIdx = lines.ToList().FindIndex(l => l.Contains("MUST use your tools"));
        var toolsIdx = lines.ToList().FindIndex(l => l.Contains("Tools content"));
        var safetyIdx = lines.ToList().FindIndex(l => l.Contains("Safety content"));

        enforcementIdx.ShouldBeGreaterThanOrEqualTo(0);
        toolsIdx.ShouldBeGreaterThan(enforcementIdx);
        safetyIdx.ShouldBeGreaterThan(toolsIdx);
    }

    private sealed class StaticSection(int order, IReadOnlyList<string> lines) : IContextSection
    {
        public int Order => order;
        public bool ShouldInclude(ContextResolutionContext context) => true;
        public IReadOnlyList<string> Build(ContextResolutionContext context) => lines;
    }
}

public sealed class IContextSectionIdentityTests
{
    [Fact]
    public void DefaultImplementation_ReturnsNull()
    {
        var section = new MinimalSection();

        // The default interface implementation should return null
        IContextSection iface = section;
        iface.SectionId.ShouldBeNull();
    }

    /// <summary>
    /// A minimal IContextSection that does NOT override SectionId, relying on the default.
    /// </summary>
    private sealed class MinimalSection : IContextSection
    {
        public int Order => 0;
        public bool ShouldInclude(ContextResolutionContext context) => true;
        public IReadOnlyList<string> Build(ContextResolutionContext context) => [];
    }
}
