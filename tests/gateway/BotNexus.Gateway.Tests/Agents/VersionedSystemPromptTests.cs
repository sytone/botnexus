using BotNexus.Gateway.Agents;
using PromptPlacement = BotNexus.Gateway.Prompts.PromptPlacement;

namespace BotNexus.Gateway.Tests.Agents;

public sealed class VersionedSystemPromptTests
{
    [Fact]
    public void Compose_ExposesSourceMetadataWithoutAddingItToThePrompt()
    {
        var composition = SystemPromptBuilder.Compose(CreateParams());

        composition.Sections.Select(section => section.Definition.Id).Distinct().Count()
            .ShouldBe(composition.Sections.Count);
        foreach (var section in composition.Sections)
        {
            section.Definition.Owner.ShouldNotBeNullOrWhiteSpace();
            section.Definition.Name.ShouldNotBeNullOrWhiteSpace();
            section.SourceRevision.ShouldNotBeNullOrWhiteSpace();
            section.Utf8Bytes.ShouldBeGreaterThan(0);
            composition.Text.ShouldNotContain(section.Checksum);
        }
    }

    [Fact]
    public void Compose_MemoryProvenanceDoesNotDependOnItsFilename()
    {
        var parameters = CreateParams() with
        {
            ContextFiles =
            [
                new ContextFile("archive/custom.md", "CUSTOM_MEMORY") { Placement = BotNexus.Gateway.Prompts.PromptPlacement.Memory }
            ]
        };
        var composition = SystemPromptBuilder.Compose(parameters);
        composition.StablePrefix.ShouldNotContain("CUSTOM_MEMORY");
        composition.DynamicContext.ShouldContain("CUSTOM_MEMORY");
        SystemPromptBuilder.Build(parameters with { Scope = BotNexus.Gateway.Abstractions.Agents.ConversationScope.Shared })
            .ShouldNotContain("CUSTOM_MEMORY");
    }

    [Theory]
    [InlineData(PromptPlacement.Core)]
    [InlineData(PromptPlacement.Capability)]
    [InlineData(PromptPlacement.Runtime)]
    [InlineData(PromptPlacement.Skills)]
    public void Compose_UnsupportedFilePlacementFailsInsteadOfSilentlyMovingContent(PromptPlacement placement)
    {
        var parameters = CreateParams() with
        {
            ContextFiles = [new ContextFile("custom.md", "CUSTOM_CONTEXT") { Placement = placement }]
        };
        Should.Throw<InvalidOperationException>(() => SystemPromptBuilder.Compose(parameters))
            .Message.ShouldContain("placement");
    }

    [Fact]
    public void Build_OrdersCoreWorldPersonaCapabilitiesThenRuntimeMemoryAndConversation()
    {
        var prompt = SystemPromptBuilder.Build(CreateParams());
        var anchors = new[]
        {
            "<core>", "WORLD_SENTINEL", "SOUL_SENTINEL", "AGENT_SENTINEL", "<tooling>",
            "BOTNEXUS_CACHE_BOUNDARY", "<runtime>", "MEMORY_SENTINEL", "DAILY_SENTINEL",
            "CONVERSATION_SENTINEL", "INSTRUCTION_SENTINEL"
        };
        var previous = -1;
        foreach (var anchor in anchors)
        {
            var index = prompt.IndexOf(anchor, StringComparison.Ordinal);
            index.ShouldBeGreaterThan(previous, $"'{anchor}' must follow the preceding layer");
            previous = index;
        }
    }

    [Fact]
    public void Build_VolatileChangesLeaveStablePrefixIdentical()
    {
        var original = CreateParams();
        var runtime = original.Runtime ?? throw new InvalidOperationException("Fixture requires runtime information.");
        var files = original.ContextFiles ?? throw new InvalidOperationException("Fixture requires context files.");
        var changed = original with
        {
            ConversationContext = new ConversationContext("conversation-b", "CHANGED", null, "CHANGED"),
            Runtime = runtime with { SessionId = "session-b", Host = "host-b" },
            ContextFiles = files
                .Select(file => file.Path.Contains("MEMORY", StringComparison.OrdinalIgnoreCase)
                    || file.Path.StartsWith("memory", StringComparison.OrdinalIgnoreCase)
                        ? file with { Content = "CHANGED_MEMORY" } : file).ToList()
        };

        Prefix(SystemPromptBuilder.Build(original)).ShouldBe(Prefix(SystemPromptBuilder.Build(changed)));
        Prefix(SystemPromptBuilder.Build(original with { ExtraSystemPrompt = "NEW_PERSONA" }))
            .ShouldNotBe(Prefix(SystemPromptBuilder.Build(original)));
    }

    private static string Prefix(string text) =>
        text.Split("<!-- BOTNEXUS_CACHE_BOUNDARY -->", StringSplitOptions.None)[0];

    private static SystemPromptParams CreateParams() => new()
    {
        WorkspaceDir = Path.GetTempPath(),
        ToolNames = ["read", "conversation"],
        ExtraSystemPrompt = "AGENT_SENTINEL",
        Runtime = new RuntimeInfo { Model = "test", Host = "host-a", SessionId = "session-a" },
        ContextFiles =
        [
            new ContextFile("WORLD.md", "WORLD_SENTINEL"),
            new ContextFile("SOUL.md", "SOUL_SENTINEL"),
            new ContextFile("MEMORY.md", "MEMORY_SENTINEL"),
            new ContextFile("memory/2026-01-01.md", "DAILY_SENTINEL")
        ],
        ConversationContext = new ConversationContext("conversation-a", "CONVERSATION_SENTINEL", null, "INSTRUCTION_SENTINEL")
    };
}
