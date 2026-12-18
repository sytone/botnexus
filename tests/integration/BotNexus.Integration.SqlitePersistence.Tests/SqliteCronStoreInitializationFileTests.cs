using BotNexus.Cron;

namespace BotNexus.Integration.SqlitePersistence.Tests;

public sealed class SqliteCronStoreInitializationFileTests
{
    [Fact]
    public async Task GetRunActivityAsync_CancelledBeforeInitialization_DoesNotCreateDatabase()
    {
        var directory = Path.Combine(Path.GetTempPath(), "botnexus-cron-tests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "cancelled.db");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(
            () => new SqliteCronStore(path).GetRunActivityAsync(ct: cancellation.Token));

        File.Exists(path).ShouldBeFalse();
    }
}
