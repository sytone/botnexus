using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite.Tests;

/// <summary>
/// Microsoft.Data.Sqlite before 10.0.13 could lend one pooled native handle to two live connections,
/// surfacing as "cannot start a transaction within a transaction" (#4864, dotnet/efcore#39008).
/// Pinning the loaded provider is exact; a concurrency stress test only ever made the race likely.
/// </summary>
public sealed class SqliteProviderVersionTests
{
    [Fact]
    public void Loaded_provider_includes_the_pooled_owner_activation_fix()
        => typeof(SqliteConnection).Assembly.GetName().Version.ShouldNotBeNull()
            .ShouldBeGreaterThanOrEqualTo(new Version(10, 0, 13, 0));
}
