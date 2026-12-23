using System.Reflection;

namespace BotNexus.Gateway.Context.Tests;

/// <summary>
/// Behaviour tests for the attribute-declared prompt-variant registry (#2433).
/// </summary>
/// <remarks>
/// Every fixture declares its variants on a NESTED type and freezes a registry scoped to exactly
/// those types via <see cref="ContextVariantRegistry.FreezeTypes"/>. That scoping is not cosmetic:
/// the negative cases require MALFORMED declarations to exist in this assembly, and an
/// assembly-wide scan would then fail every other test in the file.
/// </remarks>
[Collection(ReflectionScanCollection.Name)]
public sealed class ContextVariantRegistryTests
{
    private const string Section = "test-section";
    private const string Ordering = "ordering-section";
    private const string Replacing = "replacing-section";

    private static ContextVariantRegistry LadderRegistry =>
        ContextVariantRegistry.FreezeTypes([typeof(Fixture)]);

    // ---- declarations under test ----

    internal static class Fixture
    {
        [ContextVariant(Section)]
        internal static IReadOnlyList<ContextRule> Default() =>
        [
            new("alpha", "default alpha"),
            new("beta", "default beta"),
            new("gamma", "default gamma")
        ];

        [ContextVariant(Section, Family = "gpt")]
        internal static IReadOnlyList<ContextRule> Gpt() =>
        [
            new("beta", "gpt beta"),
            new("delta", "gpt delta")
        ];

        [ContextVariant(Section, Family = "gpt", Version = "5")]
        internal static IReadOnlyList<ContextRule> Gpt5() =>
        [
            new("beta", "gpt5 beta"),
            ContextRule.Remove("gamma")
        ];

        [ContextVariant(Section, Family = "gemini")]
        internal static IReadOnlyList<ContextRule> Gemini() => [new("epsilon", "gemini epsilon")];
    }

    internal static class OrderingFixture
    {
        [ContextVariant(Ordering)]
        internal static IReadOnlyList<ContextRule> Default() =>
        [
            new("one", "default one"),
            new("two", "default two"),
            new("three", "default three")
        ];

        [ContextVariant(Ordering, Family = "claude")]
        internal static IReadOnlyList<ContextRule> Claude() => [new("two", "claude two")];
    }

    internal static class ReplaceFixture
    {
        [ContextVariant(Replacing)]
        internal static IReadOnlyList<ContextRule> Default() =>
        [
            new("keep", "default keep"),
            new("drop", "default drop")
        ];

        [ContextVariant(Replacing, Family = "llama", Replace = true)]
        internal static IReadOnlyList<ContextRule> Llama() => [new("only", "llama only")];
    }

    /// <summary>A property-declared rung, proving the attribute is not method-only.</summary>
    internal static class PropertyFixture
    {
        [ContextVariant("property-section")]
        internal static IReadOnlyList<ContextRule> Default => [new("p", "property default")];
    }

    // ---- malformed declarations, each isolated to its own probe type ----

    internal static class DuplicateKeyProbe
    {
        [ContextVariant("dup")]
        internal static IReadOnlyList<ContextRule> Default() => [new("a", "a")];

        [ContextVariant("dup", Family = "gpt")]
        internal static IReadOnlyList<ContextRule> One() => [new("a", "one")];

        [ContextVariant("dup", Family = "gpt")]
        internal static IReadOnlyList<ContextRule> Two() => [new("a", "two")];
    }

    internal static class NoDefaultProbe
    {
        [ContextVariant("orphan", Family = "gpt")]
        internal static IReadOnlyList<ContextRule> Gpt() => [new("a", "a")];
    }

    internal static class VersionWithoutFamilyProbe
    {
        [ContextVariant("versionless", Version = "5")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "a")];
    }

    internal static class BadGrammarProbe
    {
        [ContextVariant("grammar", Family = "GPT_5")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "a")];
    }

    internal static class DuplicateRuleIdProbe
    {
        [ContextVariant("dupe-rule")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "first"), new("a", "second")];
    }

    internal static class BlankRuleIdProbe
    {
        [ContextVariant("blank-rule")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("   ", "text")];
    }

    internal static class RemovalOnDefaultProbe
    {
        [ContextVariant("removal-default")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "a"), ContextRule.Remove("b")];
    }

    internal static class ReplaceOnDefaultProbe
    {
        [ContextVariant("replace-default", Replace = true)]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "a")];
    }

    internal static class WrongReturnTypeProbe
    {
        [ContextVariant("wrong-return")]
        internal static string Bad() => "not rules";
    }

    internal static class ParameterisedProbe
    {
        [ContextVariant("parameterised")]
        internal static IReadOnlyList<ContextRule> Bad(int unused) => [new("a", unused.ToString())];
    }

    internal static class UnparseableVersionProbe
    {
        [ContextVariant("bad-version")]
        internal static IReadOnlyList<ContextRule> Default() => [new("a", "a")];

        [ContextVariant("bad-version", Family = "gpt", Version = "five")]
        internal static IReadOnlyList<ContextRule> Bad() => [new("a", "b")];
    }

    // ---- default rung: the fail-open is gone ----

    [Fact]
    public void Resolve_UnknownFamily_FallsBackToTheDefaultRung_NotToNothing()
    {
        // The whole point of #2433: the old switch returned [] for any family it had never heard of.
        var lines = LadderRegistry.Resolve(Section, "some-unheard-of-family", "some-unheard-of-family-9");

        lines.ShouldBe(["default alpha", "default beta", "default gamma"]);
    }

    [Fact]
    public void Resolve_NullFamily_FallsBackToTheDefaultRung()
    {
        LadderRegistry.Resolve(Section, family: null)
            .ShouldBe(["default alpha", "default beta", "default gamma"]);
    }

    [Fact]
    public void Resolve_LiteralUnknownFamilySentinel_FallsBackToTheDefaultRung()
    {
        // ModelFamilyDetector returns the literal "unknown" rather than null; that sentinel must not
        // be treated as a family that could match a rung.
        LadderRegistry.Resolve(Section, ModelFamilyDetector.Unknown, "phi-4")
            .ShouldBe(["default alpha", "default beta", "default gamma"]);
    }

    [Fact]
    public void Resolve_SectionThatDeclaresNoVariants_ReturnsEmpty()
    {
        LadderRegistry.Resolve("no-such-section", "gpt").ShouldBeEmpty();
        LadderRegistry.HasSection("no-such-section").ShouldBeFalse();
        LadderRegistry.HasSection(Section).ShouldBeTrue();
    }

    // ---- overlay by rule id ----

    [Fact]
    public void Resolve_FamilyRung_OverlaysDefaultByRuleId()
    {
        var lines = LadderRegistry.Resolve(Section, "gpt", "gpt-4o");

        // beta is REWORDED in place, delta is ADDED, alpha and gamma are inherited untouched.
        lines.ShouldBe(["default alpha", "gpt beta", "default gamma", "gpt delta"]);
    }

    [Fact]
    public void Resolve_OverlayingARule_KeepsItsInheritedPosition()
    {
        // A reworded rule must not jump to the end: the instruction order around it is meaningful.
        var registry = ContextVariantRegistry.FreezeTypes([typeof(OrderingFixture)]);

        registry.Resolve(Ordering, "claude", "claude-opus-5")
            .ShouldBe(["default one", "claude two", "default three"]);
    }

    [Fact]
    public void Resolve_FamilyThatOnlyAdds_KeepsEveryDefaultRule()
    {
        LadderRegistry.Resolve(Section, "gemini", "gemini-2.5-pro")
            .ShouldBe(["default alpha", "default beta", "default gamma", "gemini epsilon"]);
    }

    // ---- ladder precedence ----

    [Fact]
    public void Resolve_FamilyAndVersion_WinsOverFamily_WhichWinsOverDefault()
    {
        var lines = LadderRegistry.Resolve(Section, "gpt", "gpt-5");

        // alpha: default. beta: gpt-5 beats gpt beats default. gamma: removed by the gpt-5 rung.
        // delta: contributed by the gpt rung and inherited through the version rung.
        lines.ShouldBe(["default alpha", "gpt5 beta", "gpt delta"]);
    }

    [Fact]
    public void Resolve_FamilyMatchesButVersionDoesNot_StopsAtTheFamilyRung()
    {
        LadderRegistry.Resolve(Section, "gpt", "gpt-4o")
            .ShouldBe(["default alpha", "gpt beta", "default gamma", "gpt delta"]);
    }

    [Fact]
    public void Resolve_ModelIdCarriesNoVersion_StopsAtTheFamilyRung()
    {
        LadderRegistry.Resolve(Section, "gpt", "gpt")
            .ShouldBe(["default alpha", "gpt beta", "default gamma", "gpt delta"]);
    }

    [Fact]
    public void Resolve_RemovalRule_DropsTheInheritedRuleAndEmitsNoBlankLine()
    {
        var lines = LadderRegistry.Resolve(Section, "gpt", "gpt-5");

        lines.ShouldNotContain("default gamma");
        lines.ShouldAllBe(static line => !string.IsNullOrWhiteSpace(line));
    }

    // ---- Replace escape hatch ----

    [Fact]
    public void Resolve_ReplaceRung_DiscardsTheDefaultEntirely()
    {
        var registry = ContextVariantRegistry.FreezeTypes([typeof(ReplaceFixture)]);

        var lines = registry.Resolve(Replacing, "llama", "llama-3");

        lines.ShouldBe(["llama only"]);
        lines.ShouldNotContain("default keep");
    }

    [Fact]
    public void Resolve_ReplaceRung_DoesNotAffectOtherFamilies()
    {
        var registry = ContextVariantRegistry.FreezeTypes([typeof(ReplaceFixture)]);

        registry.Resolve(Replacing, "gpt", "gpt-5").ShouldBe(["default keep", "default drop"]);
    }

    // ---- property-declared rungs ----

    [Fact]
    public void Freeze_AcceptsAPropertyDeclaredRung()
    {
        ContextVariantRegistry.FreezeTypes([typeof(PropertyFixture)])
            .Resolve("property-section", null)
            .ShouldBe(["property default"]);
    }

    // ---- malformed declarations are rejected AT FREEZE TIME ----

    [Fact]
    public void Freeze_DuplicateVariantKey_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(DuplicateKeyProbe)]));

        error.Message.ShouldContain("Duplicate");
    }

    [Fact]
    public void Freeze_FamilyVariantWithNoDefaultRung_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(NoDefaultProbe)]));

        error.Message.ShouldContain("no DEFAULT rung");
    }

    [Fact]
    public void Freeze_VersionWithoutFamily_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(VersionWithoutFamilyProbe)]));

        error.Message.ShouldContain("no Family");
    }

    [Fact]
    public void Freeze_FamilyViolatingTheSharedTokenGrammar_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(BadGrammarProbe)]));

        error.Message.ShouldContain("token grammar");
    }

    [Fact]
    public void Freeze_UnparseableVersion_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(UnparseableVersionProbe)]));

        error.Message.ShouldContain("ModelFamilyVersion");
    }

    [Fact]
    public void Freeze_DuplicateRuleIdWithinOneRung_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(DuplicateRuleIdProbe)]));

        error.Message.ShouldContain("twice");
    }

    [Fact]
    public void Freeze_BlankRuleId_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(BlankRuleIdProbe)]));

        error.Message.ShouldContain("blank id");
    }

    [Fact]
    public void Freeze_RemovalRuleOnTheDefaultRung_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(RemovalOnDefaultProbe)]));

        error.Message.ShouldContain("removal-shaped");
    }

    [Fact]
    public void Freeze_ReplaceOnTheDefaultRung_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(ReplaceOnDefaultProbe)]));

        error.Message.ShouldContain("nothing beneath the default");
    }

    [Fact]
    public void Freeze_MemberReturningTheWrongType_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(WrongReturnTypeProbe)]));

        error.Message.ShouldContain("IReadOnlyList<ContextRule>");
    }

    [Fact]
    public void Freeze_ParameterisedMember_Throws()
    {
        var error = Should.Throw<InvalidOperationException>(
            () => ContextVariantRegistry.FreezeTypes([typeof(ParameterisedProbe)]));

        error.Message.ShouldContain("parameterless");
    }

    // ---- the startup-frozen constraint ----

    [Fact]
    public void Resolve_DoesNotReflect_TheScanCounterIsUnchangedAcrossManyPromptBuilds()
    {
        // #2433 states reflection must NOT happen on the prompt-build path -- it would be a per-turn
        // cost on every agent. A counter incremented inside the freeze is the machine-checkable form
        // of that constraint: were Resolve to reflect, this delta could not be zero.
        var registry = LadderRegistry;
        var before = ContextVariantRegistry.ReflectionScans;

        for (var i = 0; i < 500; i++)
        {
            registry.Resolve(Section, "gpt", "gpt-5");
            registry.Resolve(Section, "unheard-of", "phi-4");
        }

        (ContextVariantRegistry.ReflectionScans - before).ShouldBe(0);
    }

    [Fact]
    public void Freeze_DoesReflect_SoTheScanCounterIsNotVacuous()
    {
        // Anti-vacuity for the test above: a counter that never moved at all would make the
        // zero-delta assertion pass for entirely the wrong reason.
        var before = ContextVariantRegistry.ReflectionScans;

        ContextVariantRegistry.FreezeTypes([typeof(Fixture)]);

        ContextVariantRegistry.ReflectionScans.ShouldBeGreaterThan(before);
    }

    [Fact]
    public void SharedRegistry_IsFrozenOnce_AndReturnsTheSameInstance()
    {
        ContextVariantRegistry.Shared.ShouldBeSameAs(ContextVariantRegistry.Shared);
    }

    [Fact]
    public void SharedRegistry_ResolutionIsRepeatableAndTriggersNoNewScan()
    {
        // Touch Shared once first so its lazy construction is not attributed to the measured window.
        ContextVariantRegistry.Shared.HasSection(ModelGuidanceSection.Id).ShouldBeTrue();
        var before = ContextVariantRegistry.ReflectionScans;

        var first = ContextVariantRegistry.Shared.Resolve(ModelGuidanceSection.Id, ModelFamilyDetector.Claude, "claude-opus-5");
        var second = ContextVariantRegistry.Shared.Resolve(ModelGuidanceSection.Id, ModelFamilyDetector.Claude, "claude-opus-5");

        first.ShouldBe(second);
        (ContextVariantRegistry.ReflectionScans - before).ShouldBe(0);
    }

    [Fact]
    public void ContextRule_Remove_ProducesANullTextRule()
    {
        ContextRule.Remove("x").Text.ShouldBeNull();
        ContextRule.Remove("x").Id.ShouldBe("x");
    }

    [Fact]
    public void Attribute_AllowsMultipleDeclarationsOnOneMember()
    {
        var usage = typeof(ContextVariantAttribute).GetCustomAttribute<AttributeUsageAttribute>();

        usage.ShouldNotBeNull();
        usage!.AllowMultiple.ShouldBeTrue();
    }
}
