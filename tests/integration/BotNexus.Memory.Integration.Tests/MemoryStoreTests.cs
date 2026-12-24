using BotNexus.Memory.Integration.Tests.TestInfrastructure;

namespace BotNexus.Memory.Integration.Tests;

/// <summary>
/// Store behaviour that depends on a real database file, such as the on-disk size reported in
/// <see cref="BotNexus.Memory.Models.MemoryStoreStats"/>.
/// </summary>
public sealed class MemoryStoreTests
{
    [Fact]
    public async Task GetStatsAsync_ReturnsCorrectCounts()
    {
        await using var context = await MemoryStoreTestContext.CreateAsync();
        await context.Store.InsertAsync(MemoryStoreTestContext.CreateEntry("entry-1", "agent-a", "alpha", createdAt: DateTimeOffset.UtcNow.AddMinutes(-2)));
        await context.Store.InsertAsync(MemoryStoreTestContext.CreateEntry("entry-2", "agent-a", "beta", createdAt: DateTimeOffset.UtcNow));

        var stats = await context.Store.GetStatsAsync();

        stats.EntryCount.ShouldBe(2);
        stats.DatabaseSizeBytes.ShouldBeGreaterThan(0);
        stats.LastIndexedAt.ShouldNotBeNull();
    }
}
