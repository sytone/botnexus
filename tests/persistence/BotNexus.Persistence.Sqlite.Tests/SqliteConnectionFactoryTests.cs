using Microsoft.Data.Sqlite;

namespace BotNexus.Persistence.Sqlite.Tests;

public sealed class SqliteConnectionFactoryTests : IDisposable
{
    private readonly SqliteMemoryDatabase _database = new(nameof(SqliteConnectionFactoryTests));

    private static async Task<long> ReadPragmaAsync(SqliteConnection connection, string pragma)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA {pragma};";
        var value = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return Convert.ToInt64(value);
    }

    private static Task<long> ReadBusyTimeoutAsync(SqliteConnection connection)
        => ReadPragmaAsync(connection, "busy_timeout");

    private static Task<long> ReadForeignKeysAsync(SqliteConnection connection)
        => ReadPragmaAsync(connection, "foreign_keys");

    [Fact]
    public void DefaultBusyTimeoutMs_is_5000()
    {
        SqliteConnectionFactory.DefaultBusyTimeoutMs.ShouldBe(5000);
    }

    [Fact]
    public async Task Create_applies_default_busy_timeout_on_open()
    {
        await using var connection = SqliteConnectionFactory.Create(_database.ConnectionString);
        await connection.OpenAsync();

        var timeout = await ReadBusyTimeoutAsync(connection);

        timeout.ShouldBe(SqliteConnectionFactory.DefaultBusyTimeoutMs);
    }

    [Fact]
    public async Task Create_reapplies_busy_timeout_after_reopen()
    {
        await using var connection = SqliteConnectionFactory.Create(_database.ConnectionString);
        await connection.OpenAsync();
        await connection.CloseAsync();
        await connection.OpenAsync();

        var timeout = await ReadBusyTimeoutAsync(connection);

        timeout.ShouldBe(SqliteConnectionFactory.DefaultBusyTimeoutMs);
    }

    [Fact]
    public async Task Create_enables_foreign_keys_on_open_and_reopen()
    {
        await using var connection = SqliteConnectionFactory.Create(_database.ConnectionString);
        await connection.OpenAsync();
        (await ReadForeignKeysAsync(connection)).ShouldBe(1);

        await connection.CloseAsync();
        await connection.OpenAsync();

        (await ReadForeignKeysAsync(connection)).ShouldBe(1);
    }

    [Fact]
    public async Task Create_rejects_a_store_with_existing_foreign_key_violations()
    {
        var noForeignKeys = new SqliteConnectionStringBuilder(_database.ConnectionString) { ForeignKeys = false }.ToString();
        await using (var seed = new SqliteConnection(noForeignKeys))
        {
            await seed.OpenAsync();
            await using var schema = seed.CreateCommand();
            schema.CommandText = """
                CREATE TABLE parent (id INTEGER PRIMARY KEY);
                CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id));
                INSERT INTO child (id, parent_id) VALUES (1, 404);
                """;
            await schema.ExecuteNonQueryAsync();
        }

        await using var connection = SqliteConnectionFactory.Create(noForeignKeys);
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await connection.OpenAsync());

        exception.Message.ShouldContain("child");
        exception.Message.ShouldContain("foreign key");
        exception.Message.ShouldContain("remediate", Case.Insensitive);
    }

    [Fact]
    public async Task Create_enforces_foreign_keys_for_cross_process_style_writers()
    {
        var noForeignKeys = new SqliteConnectionStringBuilder(_database.ConnectionString) { ForeignKeys = false }.ToString();
        await using var owner = SqliteConnectionFactory.Create(noForeignKeys);
        await owner.OpenAsync();
        await using (var schema = owner.CreateCommand())
        {
            schema.CommandText = """
                CREATE TABLE parent (id INTEGER PRIMARY KEY);
                CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id));
                """;
            await schema.ExecuteNonQueryAsync();
        }

        await using var writer = SqliteConnectionFactory.Create(noForeignKeys);
        await writer.OpenAsync();
        await using var invalidInsert = writer.CreateCommand();
        invalidInsert.CommandText = "INSERT INTO child (id, parent_id) VALUES (1, 404);";

        var exception = await Should.ThrowAsync<SqliteException>(
            async () => await invalidInsert.ExecuteNonQueryAsync());
        exception.SqliteErrorCode.ShouldBe(19);
    }

    [Fact]
    public async Task Create_honours_custom_busy_timeout()
    {
        await using var connection = SqliteConnectionFactory.Create(_database.ConnectionString, busyTimeoutMs: 1234);
        await connection.OpenAsync();

        var timeout = await ReadBusyTimeoutAsync(connection);

        timeout.ShouldBe(1234);
    }

    [Fact]
    public async Task AttachBusyTimeout_applies_pragma_on_open_for_existing_connection()
    {
        await using var connection = new SqliteConnection(_database.ConnectionString);
        SqliteConnectionFactory.AttachBusyTimeout(connection);
        await connection.OpenAsync();

        var timeout = await ReadBusyTimeoutAsync(connection);

        timeout.ShouldBe(SqliteConnectionFactory.DefaultBusyTimeoutMs);
    }

    [Fact]
    public void Create_rejects_negative_timeout()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            SqliteConnectionFactory.Create("Data Source=:memory:", busyTimeoutMs: -1));
    }

    public void Dispose() => _database.Dispose();
}
