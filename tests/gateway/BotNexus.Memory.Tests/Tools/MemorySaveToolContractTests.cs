using BotNexus.Gateway.Contracts.Memory;
using BotNexus.Memory.Tools;

namespace BotNexus.Memory.Tests.Tools;

public sealed class MemorySaveToolContractTests
{
    [Fact]
    public void Contract_ExposesMemorySaveNameOnly()
    {
        var tool = new MemorySaveTool(new StubAgentMemory(), "agent-a");

        tool.Name.ShouldBe("memory_save");
        tool.Label.ShouldBe("Memory Save");
        tool.Definition.Description.ShouldContain("Append markdown memory notes");
    }

    [Fact]
    public async Task PrepareArguments_WithFilePath_ProducesSaveArguments()
    {
        var tool = new MemorySaveTool(new StubAgentMemory(), "agent-a");

        var prepared = await tool.PrepareArgumentsAsync(
            new Dictionary<string, object?>
            {
                ["content"] = "remember this",
                ["file_path"] = @"memory\2026-01-01.md"
            });

        prepared.Count.ShouldBe(2);
        prepared["content"].ShouldBe("remember this");
        prepared["file_path"].ShouldBe(@"memory\2026-01-01.md");
    }

    private sealed class StubAgentMemory : IAgentMemory
    {
        public Task<AgentMemoryContext> GetPromptContextAsync(AgentMemoryContextRequest request, CancellationToken ct = default)
            => Task.FromResult(AgentMemoryContext.Empty);
        public Task SaveAsync(AgentMemorySaveRequest request, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMemorySearchResult>> SearchAsync(AgentMemorySearchRequest request, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<AgentMemorySearchResult>>([]);
        public Task<AgentMemorySearchResult?> GetAsync(string entryId, CancellationToken ct = default) => Task.FromResult<AgentMemorySearchResult?>(null);
        public Task OnSessionCompleteAsync(AgentMemorySessionEvent sessionEvent, CancellationToken ct = default) => Task.CompletedTask;
        public Task ConsolidateAsync(AgentMemoryConsolidateRequest request, CancellationToken ct = default) => Task.CompletedTask;
    }
}
