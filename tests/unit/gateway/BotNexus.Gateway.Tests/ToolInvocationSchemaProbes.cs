using Microsoft.Data.Sqlite;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// Raw SQLite query probes shared by the in-memory <c>ToolInvocationSchemaTests</c> and the
/// file-backed temporary-spill tests in the gateway integration project.
/// </summary>
internal static class ToolInvocationSchemaProbes
{
    internal static async Task<List<string>> ReadStringsAsync(SqliteConnection connection, string sql, int ordinal = 0)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();
        while (await reader.ReadAsync()) values.Add(reader.GetString(ordinal));
        return values;
    }

    internal static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
