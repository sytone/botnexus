using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

public sealed class ContextCompositionTests
{
    [Fact]
    public void SourceRevisions_PreserveFieldAndDependencyGroupBoundaries()
    {
        ContextRevision.Compute(["a", "bc"]).ShouldNotBe(ContextRevision.Compute(["ab", "c"]));
        ContextRevision.Compute(["a"], ["b"]).ShouldNotBe(ContextRevision.Compute(["a", "b"]));
        ContextRevision.Compute(new string?[] { null }).ShouldNotBe(ContextRevision.Compute([string.Empty]));
    }

    [Fact]
    public void Compose_OrdersPlacementsAndReusesUnchangedSnapshots()
    {
        var core = new CountingSection("core", ContextPlacement.Core);
        var memory = new CountingSection("memory", ContextPlacement.Memory);
        var cache = new ContextSnapshotCache();
        var pipeline = new ContextPipeline(cache).Add(memory).Add(core);
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath(), CacheIdentity = "private-session" };

        var first = pipeline.Compose(context);
        var second = pipeline.Compose(context);

        first.StablePrefix.ShouldBe("core:1");
        first.DynamicContext.ShouldBe("memory:1");
        first.Text.ShouldBe("core:1\n<!-- BOTNEXUS_CACHE_BOUNDARY -->\nmemory:1");
        second.Sections[0].ShouldBeSameAs(first.Sections[0]);
        core.BuildCount.ShouldBe(1);
        memory.BuildCount.ShouldBe(1);

        cache.Invalidate("memory");
        var updated = pipeline.Compose(context);
        updated.StablePrefix.ShouldBe(first.StablePrefix);
        updated.DynamicContext.ShouldBe("memory:2");
        updated.Sections[0].ShouldBeSameAs(first.Sections[0]);
        updated.Sections[1].Checksum.ShouldNotBe(first.Sections[1].Checksum);
    }

    [Fact]
    public void Compose_ChangingScopeDoesNotReusePrivateSnapshots()
    {
        var section = new CountingSection("memory", ContextPlacement.Memory);
        var pipeline = new ContextPipeline(new ContextSnapshotCache()).Add(section);
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath(), CacheIdentity = "private" };

        _ = pipeline.Compose(context);
        _ = pipeline.Compose(context with { CacheIdentity = "shared", IsShared = true });

        section.BuildCount.ShouldBe(2);
    }

    [Fact]
    public void Compose_RejectsDuplicateIdsAndOversizedRequiredContent()
    {
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath() };
        var duplicate = new ContextPipeline()
            .Add(new CountingSection("same", ContextPlacement.Core))
            .Add(new CountingSection("same", ContextPlacement.Memory));
        Should.Throw<InvalidOperationException>(() => duplicate.Compose(context)).Message.ShouldContain("same");

        var section = new CountingSection("required", ContextPlacement.Core, maxBytes: 1);
        Should.Throw<InvalidOperationException>(() => new ContextPipeline().Add(section).Compose(context))
            .Message.ShouldContain("required");
    }

    [Fact]
    public void Compose_VisibilityIsCheckedBeforeResolvingPrivateContent()
    {
        var section = new CountingSection("private", ContextPlacement.Memory, visibility: ContextVisibility.OwnerPrivate);
        var composition = new ContextPipeline().Add(section).Compose(
            new ContextResolutionContext { WorkspaceDir = Path.GetTempPath(), IsShared = true });

        composition.Sections.ShouldBeEmpty();
        section.BuildCount.ShouldBe(0);
    }

    [Fact]
    public void Compose_BudgetUsesSerializedUtf8BytesRatherThanCharacterCount()
    {
        var definition = new ContextSectionDefinition(
            "unicode", "Unicode context", "test", ContextKind.Context, ContextScope.Session,
            ContextVisibility.Shared, ContextPlacement.Memory, 0, ContextRefresh.SourceChange, 3);
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath() };
        var oversized = new LambdaContextSection(0, _ => ["\uD83D\uDE80"], definition: definition);
        Should.Throw<InvalidOperationException>(() => new ContextPipeline().Add(oversized).Compose(context));

        var exact = new LambdaContextSection(0, _ => [string.Empty, "\uD83D\uDE80", string.Empty],
            definition: definition with { MaxBytes = 4 });
        new ContextPipeline().Add(exact).Compose(context).Sections.ShouldHaveSingleItem().Utf8Bytes.ShouldBe(4);
    }

    [Fact]
    public void Compose_OmitsSectionsWhoseResolvedContentContainsOnlyEmptyLines()
    {
        var section = new LambdaContextSection(0, _ => [string.Empty, string.Empty], xmlTag: "empty");
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath() };

        new ContextPipeline().Add(section).Compose(context).Sections.ShouldBeEmpty();
    }

    [Fact]
    public void BuildLines_RefreshesLegacyFormattingEvenWhenSerializedChecksumIsUnchanged()
    {
        IReadOnlyList<string> lines = ["CONTENT", string.Empty];
        var section = new LambdaContextSection(0, _ => lines);
        var pipeline = new ContextPipeline().Add(section);
        var context = new ContextResolutionContext { WorkspaceDir = Path.GetTempPath() };
        pipeline.BuildLines(context).ShouldBe(lines);

        lines = [string.Empty, "CONTENT"];
        pipeline.BuildLines(context).ShouldBe(lines);
    }

    private sealed class CountingSection(
        string id,
        ContextPlacement placement,
        int? maxBytes = null,
        ContextVisibility visibility = ContextVisibility.Shared) : IContextSection
    {
        public int BuildCount { get; private set; }
        public int Order => 1;
        public ContextSectionDefinition Definition => new(id, id, "test", ContextKind.Context,
            ContextScope.Session, visibility, placement, Order, ContextRefresh.SourceChange, maxBytes);
        public bool ShouldInclude(ContextResolutionContext context) => true;
        public string? GetSourceRevision(ContextResolutionContext context) => "source-v1";
        public IReadOnlyList<string> Build(ContextResolutionContext context) => [$"{id}:{++BuildCount}"];
    }
}
