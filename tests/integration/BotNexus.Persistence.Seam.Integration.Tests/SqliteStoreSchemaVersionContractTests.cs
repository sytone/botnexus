using System.Globalization;
using BotNexus.Cron;
using BotNexus.Domain.Primitives;
using BotNexus.Extensions.Channels.Matrix;
using BotNexus.Gateway.Configuration.Store;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Extensions;
using BotNexus.Gateway.Nav;
using BotNexus.Gateway.Sessions;
using BotNexus.Gateway.Tools;
using BotNexus.Gateway.Webhooks;
using BotNexus.Persistence.Sqlite;
using BotNexus.Persistence.Sqlite.Telemetry;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Persistence.Seam.Integration.Tests;

/// <summary>
/// Clause 1 of #2835 for every direct SQLite store: first use leaves the store's schema version on
/// disk in both slots. The migrator's own tests prove the mechanism; this proves each store calls it,
/// which only fails when a store adopts the constant but forgets the call. Needs real files because
/// the migrator does not version in-memory databases.
/// </summary>
public sealed class SqliteStoreSchemaVersionContractTests : IDisposable
{
    private static readonly Dictionary<string, (int Version, Func<string, Task> FirstUse)> Stores = new()
    {
        ["cron"] = (SqliteCronStore.CurrentSchemaVersion, path => new SqliteCronStore(path).InitializeAsync()),
        ["sessions"] = (SqliteSessionStore.CurrentSchemaVersion, path => new SqliteSessionStore(
            $"Data Source={path};Pooling=False", NullLogger<SqliteSessionStore>.Instance, new InMemoryConversationStore())
            .GetAsync(SessionId.From("missing"))),
        ["config"] = (SqliteConfigStore.CurrentSchemaVersion, path =>
            new SqliteConfigStore($"Data Source={path};Pooling=False").ReadEntriesAsync()),
        ["conversations"] = (SqliteConversationStore.CurrentSchemaVersion, path => new SqliteConversationStore(
            $"Data Source={path};Pooling=False", NullLogger<SqliteConversationStore>.Instance)
            .GetAsync(ConversationId.From("missing"))),
        ["extension-state"] = (SqliteExtensionStateStore.CurrentSchemaVersion, path => new SqliteExtensionStateStore(path).InitializeAsync()),
        ["nav-order"] = (SqliteNavOrderStore.CurrentSchemaVersion, path => new SqliteNavOrderStore(path).InitializeAsync()),
        ["tools"] = (SqliteToolStore.CurrentSchemaVersion, path => new SqliteToolStore(path).InitializeAsync()),
        // Both webhook stores share one file and one version; each must stamp it.
        ["webhook-registrations"] = (SqliteWebhookRegistrationStore.CurrentSchemaVersion, path => new SqliteWebhookRegistrationStore(path).InitializeAsync()),
        ["webhook-runs"] = (SqliteWebhookRunStore.CurrentSchemaVersion, path => new SqliteWebhookRunStore(path).InitializeAsync()),
        // Production gives both webhook stores one path: the second must accept the first's stamp.
        ["webhook-shared-file"] = (SqliteWebhookRunStore.CurrentSchemaVersion, async path =>
        {
            await new SqliteWebhookRegistrationStore(path).InitializeAsync();
            await new SqliteWebhookRunStore(path).InitializeAsync();
        }),
        ["usage-telemetry"] = (SqliteUsageTelemetryStore.CurrentSchemaVersion, path =>
            new SqliteUsageTelemetryStore(path).IncrementAsync("skills", "some-skill", "invocations")),
        ["matrix-cursor"] = (SqliteMatrixSyncCursorStore.CurrentSchemaVersion, path =>
            new SqliteMatrixSyncCursorStore(path).GetAsync("agent", "account")),
    };

    private readonly string _directory =
        Directory.CreateTempSubdirectory("botnexus-store-schema-version-").FullName;

    public static TheoryData<string> StoreNames => new(Stores.Keys);

    [Theory]
    [MemberData(nameof(StoreNames))]
    public async Task First_use_records_schema_version_in_both_slots(string store)
    {
        var (version, firstUse) = Stores[store];
        var path = Path.Combine(_directory, store + ".db");

        await firstUse(path);

        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();

        using var meta = connection.CreateCommand();
        meta.CommandText = $"SELECT value FROM {SqliteStoreIdentity.TableName} WHERE key = $key;";
        meta.Parameters.AddWithValue("$key", SqliteSchemaVersion.SchemaVersionKey);
        (meta.ExecuteScalar() as string).ShouldBe(version.ToString(CultureInfo.InvariantCulture));

        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA user_version;";
        Convert.ToInt32(pragma.ExecuteScalar(), CultureInfo.InvariantCulture).ShouldBe(version);
    }

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolsUnder(_directory);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup: Windows may briefly retain a SQLite sidecar handle.
        }
    }
}