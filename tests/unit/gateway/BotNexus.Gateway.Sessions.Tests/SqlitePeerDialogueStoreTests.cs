using BotNexus.Gateway.Sessions;

namespace BotNexus.Gateway.Sessions.Tests;

/// <summary>
/// The store requires a durable file, so its behaviour tests live in
/// BotNexus.Gateway.Sessions.Integration.Tests; only the in-memory rejection stays here.
/// </summary>
public sealed class SqlitePeerDialogueStoreTests
{
    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=peers.db;Mode=Memory")]
    [InlineData("Data Source=file:/peers?vfs=memdb")]
    [InlineData("Data Source=peers.db;Mode=ReadOnly")]
    public void Constructor_RejectsStoresThatCannotDurablyAdmitMessages(string connectionString)
        => Should.Throw<ArgumentException>(() => new SqlitePeerDialogueStore(connectionString, TimeProvider.System));
}
