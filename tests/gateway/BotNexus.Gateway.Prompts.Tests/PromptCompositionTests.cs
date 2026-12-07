using BotNexus.Gateway.Prompts;

namespace BotNexus.Gateway.Prompts.Tests;

public sealed class PromptCompositionTests
{
    [Fact]
    public void SourceRevisions_PreserveFieldAndDependencyGroupBoundaries()
    {
        PromptRevision.Compute(["a", "bc"]).ShouldNotBe(PromptRevision.Compute(["ab", "c"]));
        PromptRevision.Compute(["a"], ["b"]).ShouldNotBe(PromptRevision.Compute(["a", "b"]));
        PromptRevision.Compute(new string?[] { null }).ShouldNotBe(PromptRevision.Compute([string.Empty]));
    }

    [Fact]
    public void Compose_OrdersPlacementsAndReusesUnchangedSnapshots()
    {
        var core = new CountingSection("core", PromptPlacement.Core);
        var memory = new CountingSection("memory", PromptPlacement.Memory);
        var cache = new PromptSnapshotCache();
        var pipeline = new PromptPipeline(cache).Add(memory).Add(core);
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath(), CacheIdentity = "private-session" };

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
        var section = new CountingSection("memory", PromptPlacement.Memory);
        var pipeline = new PromptPipeline(new PromptSnapshotCache()).Add(section);
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath(), CacheIdentity = "private" };

        _ = pipeline.Compose(context);
        _ = pipeline.Compose(context with { CacheIdentity = "shared", IsShared = true });

        section.BuildCount.ShouldBe(2);
    }

    [Fact]
    public void Compose_RejectsDuplicateIdsAndOversizedRequiredContent()
    {
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath() };
        var duplicate = new PromptPipeline()
            .Add(new CountingSection("same", PromptPlacement.Core))
            .Add(new CountingSection("same", PromptPlacement.Memory));
        Should.Throw<InvalidOperationException>(() => duplicate.Compose(context)).Message.ShouldContain("same");

        var section = new CountingSection("required", PromptPlacement.Core, maxBytes: 1);
        Should.Throw<InvalidOperationException>(() => new PromptPipeline().Add(section).Compose(context))
            .Message.ShouldContain("required");
    }

    [Fact]
    public void Compose_VisibilityIsCheckedBeforeResolvingPrivateContent()
    {
        var section = new CountingSection("private", PromptPlacement.Memory, visibility: PromptVisibility.OwnerPrivate);
        var composition = new PromptPipeline().Add(section).Compose(
            new PromptContext { WorkspaceDir = Path.GetTempPath(), IsShared = true });

        composition.Sections.ShouldBeEmpty();
        section.BuildCount.ShouldBe(0);
    }

    [Fact]
    public void Compose_BudgetUsesSerializedUtf8BytesRatherThanCharacterCount()
    {
        var definition = new PromptSectionDefinition(
            "unicode", "Unicode context", "test", PromptKind.Context, PromptScope.Session,
            PromptVisibility.Shared, PromptPlacement.Memory, 0, PromptRefresh.SourceChange, 3);
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath() };
        var oversized = new LambdaPromptSection(0, _ => ["\uD83D\uDE80"], definition: definition);
        Should.Throw<InvalidOperationException>(() => new PromptPipeline().Add(oversized).Compose(context));

        var exact = new LambdaPromptSection(0, _ => [string.Empty, "\uD83D\uDE80", string.Empty],
            definition: definition with { MaxBytes = 4 });
        new PromptPipeline().Add(exact).Compose(context).Sections.ShouldHaveSingleItem().Utf8Bytes.ShouldBe(4);
    }

    [Fact]
    public void Compose_OmitsSectionsWhoseResolvedContentContainsOnlyEmptyLines()
    {
        var section = new LambdaPromptSection(0, _ => [string.Empty, string.Empty], xmlTag: "empty");
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath() };

        new PromptPipeline().Add(section).Compose(context).Sections.ShouldBeEmpty();
    }

    [Fact]
    public void BuildLines_RefreshesLegacyFormattingEvenWhenSerializedChecksumIsUnchanged()
    {
        IReadOnlyList<string> lines = ["CONTENT", string.Empty];
        var section = new LambdaPromptSection(0, _ => lines);
        var pipeline = new PromptPipeline().Add(section);
        var context = new PromptContext { WorkspaceDir = Path.GetTempPath() };
        pipeline.BuildLines(context).ShouldBe(lines);

        lines = [string.Empty, "CONTENT"];
        pipeline.BuildLines(context).ShouldBe(lines);
    }

    private sealed class CountingSection(
        string id,
        PromptPlacement placement,
        int? maxBytes = null,
        PromptVisibility visibility = PromptVisibility.Shared) : IPromptSection
    {
        public int BuildCount { get; private set; }
        public int Order => 1;
        public PromptSectionDefinition Definition => new(id, id, "test", PromptKind.Context,
            PromptScope.Session, visibility, placement, Order, PromptRefresh.SourceChange, maxBytes);
        public bool ShouldInclude(PromptContext context) => true;
        public string? GetSourceRevision(PromptContext context) => "source-v1";
        public IReadOnlyList<string> Build(PromptContext context) => [$"{id}:{++BuildCount}"];
    }
}
