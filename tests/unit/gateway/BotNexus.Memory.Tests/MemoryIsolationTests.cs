using BotNexus.Domain.Primitives;
using BotNexus.Memory;
using BotNexus.Memory.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;

namespace BotNexus.Memory.Tests;

public sealed class MemoryIsolationTests
{
    [Fact]
    public async Task AgentA_CannotSearch_AgentB_Memories()
    {
        using var dbA = new InMemorySqliteDatabase();
        using var dbB = new InMemorySqliteDatabase();
        await using var factory = new MemoryStoreFactory(agentId => agentId == "agent-a" ? dbA.DataSource : dbB.DataSource);

        var storeA = factory.Create(AgentId.From("agent-a"));
        var storeB = factory.Create(AgentId.From("agent-b"));
        await storeA.InitializeAsync();
        await storeB.InitializeAsync();

        await storeA.InsertAsync(MemoryStoreTestContext.CreateEntry("a-1", "agent-a", "appleonlymemory"));
        await storeB.InsertAsync(MemoryStoreTestContext.CreateEntry("b-1", "agent-b", "bananaonlymemory"));

        var agentASearch = await storeA.SearchAsync("bananaonlymemory");
        var agentBSearch = await storeB.SearchAsync("bananaonlymemory");

        agentASearch.ShouldBeEmpty();
        agentBSearch.ShouldHaveSingleItem().Id.ShouldBe("b-1");
    }
}
