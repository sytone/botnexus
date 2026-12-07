using BotNexus.Gateway.Context;

namespace BotNexus.Gateway.Context.Tests;

[Collection(ReflectionScanCollection.Name)]
public sealed class ContextSectionDiscoveryTests
{
    [Fact]
    public void ShellSection_IsAConcreteContextProducer()
    {
        typeof(IContextSection).IsAssignableFrom(typeof(ShellEfficiencySection)).ShouldBeTrue();
        typeof(ShellEfficiencySection).IsAbstract.ShouldBeFalse();
    }

    [Fact]
    public void FreezeTypes_LoadsConcreteSectionsWithoutRegistration()
    {
        var registry = ContextSectionRegistry.FreezeTypes([typeof(ShellEfficiencySection), typeof(ContextSection)]);

        registry.Sections.Count.ShouldBe(1);
        registry.Sections[0].ShouldBeOfType<ShellEfficiencySection>();
    }

    [Fact]
    public void FreezeTypes_RejectsDuplicateIdentitiesAtDiscovery()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            ContextSectionRegistry.FreezeTypes([typeof(ShellEfficiencySection), typeof(ShellEfficiencySection)]));

        error.Message.ShouldContain("shell-efficiency");
    }

    [Fact]
    public void FreezeTypes_RejectsSectionsThatCannotBeConstructed()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            ContextSectionRegistry.FreezeTypes([typeof(InvalidSection)]));

        error.Message.ShouldContain(nameof(InvalidSection));
    }

    [Fact]
    public void SharedRegistry_IncludesCompiledBuiltInsAndKeepsDiscoveryOutOfComposition()
    {
        var registry = ContextSectionRegistry.Shared;
        registry.Sections.ShouldContain(section => section is ShellEfficiencySection);
        registry.Sections.ShouldContain(section => section is CoreSection);
        var scans = ContextSectionRegistry.ReflectionScans;

        _ = SystemContextBuilder.Build(new() { WorkspaceDir = Path.GetTempPath() });
        _ = SystemContextBuilder.Build(new() { WorkspaceDir = Path.GetTempPath() });

        ContextSectionRegistry.Shared.ShouldBeSameAs(registry);
        ContextSectionRegistry.ReflectionScans.ShouldBe(scans);
    }

    [Fact]
    public void IdentityMode_EmitsOnlyUnwrappedIdentityAndIgnoresSuppressedFileInputs()
    {
        var composition = SystemContextBuilder.Compose(new()
        {
            WorkspaceDir = Path.GetTempPath(),
            SystemContextMode = SystemContextMode.None,
            ContextFiles = [new("unsupported.md", "not admitted") { Placement = ContextPlacement.Core }]
        });

        composition.Text.ShouldBe("You are a personal assistant running inside BotNexus.");
        composition.Sections.Count.ShouldBe(1);
        composition.Sections[0].XmlTag.ShouldBeNull();
        composition.IncludeCacheBoundary.ShouldBeFalse();
    }

    [Fact]
    public void Compose_RefreshesWorkspaceTimeGuidanceWhenTimezoneEligibilityChanges()
    {
        var parameters = new SystemContextParams
        {
            WorkspaceDir = Path.GetTempPath(),
            SnapshotCache = new()
        };
        var before = SystemContextBuilder.Compose(parameters);
        var after = SystemContextBuilder.Compose(parameters with { UserTimezone = "UTC" });

        before.Sections.Single(section => section.Definition.Id == "workspace").Lines
            .ShouldNotContain(line => line.Contains("get_datetime", StringComparison.Ordinal));
        after.Sections.Single(section => section.Definition.Id == "workspace").Lines
            .ShouldContain(line => line.Contains("get_datetime", StringComparison.Ordinal));
        after.Text.ShouldNotContain("session_status");
    }

    public sealed class InvalidSection(string dependency) : ContextSection(
        "invalid", "Invalid constructor", 0, ContextPlacement.Core)
    {
        public override IReadOnlyList<string> Build(ContextResolutionContext context) => [dependency];
    }
}
