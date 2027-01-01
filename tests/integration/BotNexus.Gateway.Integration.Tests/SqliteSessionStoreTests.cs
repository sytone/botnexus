using System.Text.Json;
using BotNexus.Accounting;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;
using BotNexus.Agent.Providers.Core.Streaming;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Sessions;
using BotNexus.Gateway.Abstractions.Conversations;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Conversations;
using BotNexus.Gateway.Sessions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Integration.Tests;

/// <summary>
/// File-backed SqliteSessionStore cases split from the unit-project class: lazy creation of the
/// physical database file and WAL journaling are only observable on a real file.
/// </summary>
public sealed class SqliteSessionStoreTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BeginProviderUsageWriter_ColdStore_PersistsAndRetiresMarkerWithoutSessionSetup(bool confirmed)
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var writer = Guid.NewGuid();
        store.BeginProviderUsageWriter(writer);

        await using var observer = new SqliteConnection(fixture.ConnectionString);
        await observer.OpenAsync();
        await using var command = observer.CreateCommand();
        command.CommandText = "SELECT writer_id FROM provider_usage_writers";
        (await command.ExecuteScalarAsync()).ShouldBe(writer.ToString("N"));
        const string sessionTables = """
            SELECT count(*) FROM sqlite_master WHERE type = 'table'
                AND name IN ('sessions', 'provider_usage_state', 'provider_attempt_usage');
            """;
        command.CommandText = sessionTables;
        (await command.ExecuteScalarAsync()).ShouldBe(0L);

        await store.EndProviderUsageWriterAsync(writer, confirmed);
        command.CommandText = "SELECT count(*) FROM provider_usage_writers";
        (await command.ExecuteScalarAsync()).ShouldBe(0L);
        command.CommandText = sessionTables;
        (await command.ExecuteScalarAsync()).ShouldBe(0L);
    }

    [Fact]
    public async Task BeginProviderUsageWriter_FullTable_ReclaimsOnlyStaleSlotAndPreservesUncertainty()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("prior");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        await store.AppendProviderUsageAsync(Measured(owner));
        (await store.ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeFalse();
        var active = Guid.NewGuid();
        store.BeginProviderUsageWriter(active);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE slots(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM slots WHERE n < 127)
                INSERT INTO provider_usage_writers(writer_id, process_id, started_ticks)
                SELECT 'slot-' || n, process_id, started_ticks FROM slots CROSS JOIN provider_usage_writers;
                """;
            await command.ExecuteNonQueryAsync();
            Should.Throw<InvalidOperationException>(() => store.BeginProviderUsageWriter(Guid.NewGuid()));
            command.CommandText = "UPDATE provider_usage_writers SET started_ticks = 0 WHERE writer_id = 'slot-1'";
            (await command.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        var replacement = Guid.NewGuid();
        store.BeginProviderUsageWriter(replacement);
        await store.EndProviderUsageWriterAsync(replacement, true);
        await store.EndProviderUsageWriterAsync(active, true);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM provider_usage_writers WHERE writer_id LIKE 'slot-%' AND started_ticks > 0";
            (await command.ExecuteNonQueryAsync()).ShouldBe(126);
            command.CommandText = "SELECT count(*) FROM provider_usage_writers";
            (await command.ExecuteScalarAsync()).ShouldBe(0L);
        }
        (await fixture.CreateStore().ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeTrue();
    }

    [Fact]
    public async Task Writer_RegistrationFailure_RejectsAdmissionBeforeAnyObservation()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        var prior = Measured(owner);
        (await store.AppendProviderUsageAsync(prior)).ShouldBe(ProviderUsageWriteResult.Stored);
        var readOnly = new SqliteSessionStore(fixture.ConnectionString + ";Mode=ReadOnly",
            NullLogger<SqliteSessionStore>.Instance, fixture.Conversations);
        var error = Should.Throw<InvalidOperationException>(() =>
            new ProviderAttemptWriter(readOnly, NullLogger<ProviderAttemptWriter>.Instance));
        error.Message.ShouldBe("Could not establish provider accounting coverage.");
        var reopened = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        reopened.Items.ShouldHaveSingleItem().ShouldBe(prior);
        reopened.IsIncomplete.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeAsync_StreamAcrossRetry_OnlyCleanDrainConfirmsCoverage(bool late)
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        (await store.AppendProviderUsageAsync(Measured(owner))).ShouldBe(ProviderUsageWriteResult.Stored);
        var source = new LlmStream();
        var providers = new ApiProviderRegistry();
        providers.Register(new UsageProvider(source));
        var writer = new ProviderAttemptWriter(store, NullLogger<ProviderAttemptWriter>.Instance);
        var client = new LlmClient(providers, new ModelRegistry(), writer.Observe, writer.AdmitStream);
        var model = new LlmModel("model", "Model", "usage", "fixture", "https://example.invalid",
            false, ["text"], new ModelCost(0, 0, 0, 0), 4096, 1024);
        var context = new BotNexus.Agent.Providers.Core.Models.Context("fixture", []);
        var options = new SimpleStreamOptions { SessionId = owner.Value };
        var terminal = await new UsageProvider().StreamSimple(model, context, options).GetResultAsync();
        source.CaptureUsage(new ReportedUsage(true, Input: 10, Output: 0));
        source.BeginRetry();
        client.StreamSimple(model, context, options).ShouldBeSameAs(source);
        if (!late) source.End(terminal);
        await writer.DisposeAsync();
        if (late)
        {
            (await fixture.CreateStore().ReadProviderUsageAsync(owner, 10)).IsIncomplete.ShouldBeTrue();
            source.End(terminal);
        }
        Should.Throw<ObjectDisposedException>(() => client.StreamSimple(model, context, options));
        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        page.IsIncomplete.ShouldBe(late);
        page.Items.Count.ShouldBe(late ? 2 : 3);
    }

    [Fact]
    public async Task RecordProviderUsageLossAsync_ReadOnlyFailure_ReopenPreservesUncertaintyWithoutInventingLossCount()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("private-owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        var item = Measured(owner);
        (await store.AppendProviderUsageAsync(item)).ShouldBe(ProviderUsageWriteResult.Stored);
        (await store.ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeFalse();
        var writerId = Guid.NewGuid();
        store.BeginProviderUsageWriter(writerId);
        var readOnly = new SqliteSessionStore(fixture.ConnectionString + ";Mode=ReadOnly",
            NullLogger<SqliteSessionStore>.Instance, fixture.Conversations);
        await Should.ThrowAsync<SqliteException>(() => readOnly.RecordProviderUsageLossAsync(owner, 1));
        (await fixture.CreateStore().ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeTrue();
        await store.EndProviderUsageWriterAsync(writerId, confirmed: false);
        var reopened = fixture.CreateStore();
        (await reopened.ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeTrue();
        (await reopened.AppendProviderUsageAsync(item)).ShouldBe(ProviderUsageWriteResult.Duplicate);
        (await reopened.AppendProviderUsageAsync(Measured(owner))).ShouldBe(ProviderUsageWriteResult.Stored);
        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        page.IsIncomplete.ShouldBeTrue();
        page.LostCount.ShouldBe(0L);
        page.Items.Count.ShouldBe(2);
        page.Items[1].ShouldBe(item);
        page.Items[1].Reported.ShouldNotBeNull().Output.ShouldBe(0);
        page.Items[1].Reported.ShouldNotBeNull().CacheRead.ShouldBeNull();
    }

    [Fact]
    public async Task RecordProviderUsageLossAsync_ReadOnlyStore_DoesNotModifyDatabase()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        var item = Measured(owner);
        (await store.AppendProviderUsageAsync(item)).ShouldBe(ProviderUsageWriteResult.Stored);
        (await store.ReadProviderUsageAsync(owner, 1)).IsIncomplete.ShouldBeFalse();

        await using var observer = new SqliteConnection(fixture.ConnectionString);
        await observer.OpenAsync();
        await using var version = observer.CreateCommand();
        version.CommandText = "PRAGMA data_version";
        var before = (await version.ExecuteScalarAsync()).ShouldBeOfType<long>();
        var readOnly = new SqliteSessionStore(fixture.ConnectionString + ";Mode=ReadOnly",
            NullLogger<SqliteSessionStore>.Instance, fixture.Conversations);
        await Should.ThrowAsync<SqliteException>(() => readOnly.RecordProviderUsageLossAsync(owner, 1));
        (await version.ExecuteScalarAsync()).ShouldBeOfType<long>().ShouldBe(before);

        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 1);
        page.IsIncomplete.ShouldBeFalse();
        page.LostCount.ShouldBe(0L);
        page.Items.ShouldHaveSingleItem().ShouldBe(item);
    }

    [Theory]
    [InlineData("IGNORE")]
    [InlineData("ABORT")]
    public async Task DisposeAsync_UnrecordableLoss_ReopenCannotCertifyPriorSuccess(string failure)
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        var item = Measured(owner);
        await using (var clean = new ProviderAttemptWriter(store, NullLogger<ProviderAttemptWriter>.Instance))
        {
            clean.Observe(item);
            clean.Observe(item);
        }
        (await fixture.CreateStore().ReadProviderUsageAsync(owner, 10)).IsIncomplete.ShouldBeFalse();
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        var reject = failure == "IGNORE" ? "RAISE(IGNORE)" : "RAISE(ABORT, 'private-error')";
        command.CommandText = $"""
            CREATE TRIGGER reject_attempt BEFORE INSERT ON provider_attempt_usage
            BEGIN SELECT RAISE(ABORT, 'private-error'); END;
            CREATE TRIGGER reject_count BEFORE UPDATE OF lost ON provider_usage_state
            BEGIN SELECT {reject}; END;
            """;
        await command.ExecuteNonQueryAsync();
        await using (var writer = new ProviderAttemptWriter(store, NullLogger<ProviderAttemptWriter>.Instance))
            writer.Observe(Measured(owner));
        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        page.IsIncomplete.ShouldBeTrue();
        page.LostCount.ShouldBe(0L);
        page.Items.ShouldHaveSingleItem().ShouldBe(item);
    }

    [Fact]
    public async Task ReadProviderUsageAsync_UnfinishedWriter_SurvivesReopenAndAnotherCleanDrain()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("owner");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent")));
        await store.AppendProviderUsageAsync(Measured(owner));
        var abandoned = Guid.NewGuid();
        store.BeginProviderUsageWriter(abandoned);
        await using (var writer = new ProviderAttemptWriter(fixture.CreateStore(), NullLogger<ProviderAttemptWriter>.Instance))
            writer.Observe(Measured(owner));
        var page = await fixture.CreateStore().ReadProviderUsageAsync(owner, 10);
        page.Items.Count.ShouldBe(2);
        page.IsIncomplete.ShouldBeTrue();
        await store.EndProviderUsageWriterAsync(abandoned, false);
        (await fixture.CreateStore().ReadProviderUsageAsync(owner, 10)).IsIncomplete.ShouldBeTrue();
        var fresh = SessionId.From("fresh");
        await store.SaveAsync(await store.GetOrCreateAsync(fresh, AgentId.From("agent")));
        await store.AppendProviderUsageAsync(Measured(fresh));
        (await fixture.CreateStore().ReadProviderUsageAsync(fresh, 10)).IsIncomplete.ShouldBeFalse();
    }

    [Fact]
    public async Task ReadProviderUsageAsync_ReusedProcessId_RecoversOnlyAbandonedWriter()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var owner = SessionId.From("prior");
        var agent = AgentId.From("agent");
        await store.SaveAsync(await store.GetOrCreateAsync(owner, agent));
        await store.AppendProviderUsageAsync(Measured(owner));
        var abandoned = Guid.NewGuid();
        var active = Guid.NewGuid();
        store.BeginProviderUsageWriter(abandoned);
        store.BeginProviderUsageWriter(active);
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE provider_usage_writers SET started_ticks = 0 WHERE writer_id = $writer";
            command.Parameters.AddWithValue("$writer", abandoned.ToString("N"));
            (await command.ExecuteNonQueryAsync()).ShouldBe(1);
        }
        var reopened = fixture.CreateStore();
        var fresh = SessionId.From("fresh");
        await reopened.SaveAsync(await reopened.GetOrCreateAsync(fresh, agent));
        await reopened.AppendProviderUsageAsync(Measured(fresh));
        (await reopened.ReadProviderUsageAsync(fresh, 1)).IsIncomplete.ShouldBeTrue();
        await store.EndProviderUsageWriterAsync(active, true);
        (await fixture.CreateStore().ReadProviderUsageAsync(fresh, 1)).IsIncomplete.ShouldBeFalse();
        var prior = await fixture.CreateStore().ReadProviderUsageAsync(owner, 1);
        prior.IsIncomplete.ShouldBeTrue();
        prior.LostCount.ShouldBe(0L);
    }

    private static ProviderAttemptUsage Measured(SessionId owner) => ProviderAttemptUsage.Create(
        new GenerationOptions { SessionId = owner.Value }, "fixture", "model", ProviderAttemptOutcome.Succeeded,
        new ReportedUsage(true, Input: 10, Output: 0));

    [Fact]
    public async Task FirstUse_AutoCreatesTables()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();

        File.Exists(fixture.DatabasePath).ShouldBeFalse();

        var session = await store.GetOrCreateAsync(SessionId.From("s1"), AgentId.From("agent-a"));
        await store.SaveAsync(session);

        File.Exists(fixture.DatabasePath).ShouldBeTrue();

        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name
            FROM sqlite_master
            WHERE type = 'table' AND name IN ('sessions', 'session_history')
            ORDER BY name
            """;

        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));

        tables.ShouldBe(new[] { "session_history", "sessions" }, ignoreOrder: false);

        await using var columnCommand = connection.CreateCommand();
        columnCommand.CommandText = "PRAGMA table_info(session_history)";
        var columns = new List<string>();
        await using var columnReader = await columnCommand.ExecuteReaderAsync();
        while (await columnReader.ReadAsync())
            columns.Add(columnReader.GetString(1));

        columns.ShouldContain("is_compaction_summary");
        columns.ShouldContain("is_history");
    }

    /// <summary>Proves WAL mode is enabled — allows concurrent reads while writing.</summary>
    [Fact]
    public async Task Database_EnablesWalMode()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        // Trigger DB init
        var session = await store.GetOrCreateAsync(SessionId.From("s1"), AgentId.From("agent-a"));
        await store.SaveAsync(session);

        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        var mode = (string?)await cmd.ExecuteScalarAsync();
        mode.ShouldBe("wal", StringCompareShould.IgnoreCase);
    }

    [Fact]
    public async Task ReadProviderUsageAsync_LegacySession_DoesNotInventMeasuredHistory()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var id = SessionId.From("legacy");
        var session = await store.GetOrCreateAsync(id, AgentId.From("agent-a"));
        session.Metadata["lastProviderPromptTokens"] = 4242;
        session.AddEntries([new SessionEntry { Role = "assistant", Content = "private-history" }]);
        await store.SaveAsync(session);

        // Reproduce the old schema without changing the session or its conversation ownership.
        await using (var connection = new SqliteConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TRIGGER start_session_provider_usage;
                DROP TRIGGER delete_session_provider_usage;
                DROP TABLE provider_attempt_usage;
                DROP TABLE provider_usage_state;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var reopened = new SqliteSessionStore(fixture.ConnectionString, NullLogger<SqliteSessionStore>.Instance,
            fixture.Conversations);
        var page = await reopened.ReadProviderUsageAsync(id, 10);
        page.Items.ShouldBeEmpty();
        page.IsIncomplete.ShouldBeTrue();
        page.NextCursor.ShouldBeNull();
        var item = ProviderAttemptUsage.Create(new GenerationOptions { SessionId = id.Value }, "fixture", "model",
            ProviderAttemptOutcome.Succeeded, new ReportedUsage(true, Input: 10, Output: 1));
        (await reopened.AppendProviderUsageAsync(item)).ShouldBe(ProviderUsageWriteResult.Stored);
        var mixed = await reopened.ReadProviderUsageAsync(id, 10);
        mixed.Items.ShouldHaveSingleItem().ShouldBe(item);
        mixed.IsIncomplete.ShouldBeTrue();
    }

    [Fact]
    public async Task ReadProviderUsageAsync_RestartAndEviction_PagesOncePerAttemptAndDeletesBySession()
    {
        using var fixture = new StoreFixture();
        var conversations = new InMemoryConversationStore();
        SqliteSessionStore Open() => new(fixture.ConnectionString, NullLogger<SqliteSessionStore>.Instance,
            conversations, cacheCapacity: 1);
        var store = Open();
        var id = SessionId.From("primary");
        var other = SessionId.From("other");
        var agent = AgentId.From("agent-a");
        var session = await store.GetOrCreateAsync(id, agent);
        await store.SaveAsync(session);
        var attempts = new List<ProviderAttemptUsage>();
        var providers = new ApiProviderRegistry();
        providers.Register(new UsageProvider());
        var client = new LlmClient(providers, new ModelRegistry(), attempts.Add);
        var model = new LlmModel("model", "Model", "usage", "fixture", "https://example.invalid",
            false, ["text"], new ModelCost(0, 0, 0, 0), 4096, 1024);
        async Task RecordAsync(SessionId target)
        {
            var before = attempts.Count;
            await client.CompleteSimpleAsync(model, new BotNexus.Agent.Providers.Core.Models.Context("private-prompt", []),
                new SimpleStreamOptions { SessionId = target.Value, ApiKey = "private-key" });
            attempts.Count.ShouldBe(before + 1);
            await store.AppendProviderUsageAsync(attempts[^1]);
        }

        for (var i = 0; i < 3; i++)
            await RecordAsync(id);
        await store.AppendProviderUsageAsync(attempts[0]);
        await store.SaveAsync(session);
        await store.SaveAsync(await store.GetOrCreateAsync(other, agent));
        await RecordAsync(other);
        (await store.GetAsync(id)).ShouldNotBeNull().ShouldNotBeSameAs(session);
        var reopened = Open();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => reopened.ReadProviderUsageAsync(id, 0));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => reopened.ReadProviderUsageAsync(id, int.MaxValue));
        var first = await reopened.ReadProviderUsageAsync(id, 2);
        first.Items.Select(x => x.AttemptId).ShouldBe(new[] { attempts[2].AttemptId, attempts[1].AttemptId });
        var cursor = first.NextCursor.ShouldNotBeNull();
        await RecordAsync(id);
        var last = await Open().ReadProviderUsageAsync(id, 2, cursor);
        last.Items.ShouldHaveSingleItem().AttemptId.ShouldBe(attempts[0].AttemptId);
        last.NextCursor.ShouldBeNull();
        var all = await reopened.ReadProviderUsageAsync(id, 10);
        all.Items.Count.ShouldBe(4);
        all.Items.Select(x => x.AttemptId).ShouldBeUnique();
        all.Items[0].AttemptId.ShouldBe(attempts[4].AttemptId);
        all.Items.ShouldAllBe(x => x.SessionId == id.Value && x.Provider == "fixture" && x.ModelId == "model");
        foreach (var item in all.Items)
        {
            var usage = item.Reported.ShouldNotBeNull();
            usage.Input.ShouldBe(20);
            usage.CacheRead.ShouldBe(0);
            usage.CacheWrite.ShouldBeNull();
            usage.Output.ShouldBe(3);
            usage.TotalTokens.ShouldBeNull();
        }
        JsonSerializer.Serialize(all).ShouldNotContain("private-");
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(fixture.DatabasePath).ShouldNotBeNull()))
        {
            var bytes = await File.ReadAllBytesAsync(file);
            System.Text.Encoding.UTF8.GetString(bytes).ShouldNotContain("private-");
        }

        await reopened.DeleteAsync(id);
        var afterDelete = Open();
        (await afterDelete.ReadProviderUsageAsync(id, 2)).Items.ShouldBeEmpty();
        (await afterDelete.ReadProviderUsageAsync(other, 2)).Items.ShouldHaveSingleItem()
            .AttemptId.ShouldBe(attempts[3].AttemptId);
    }

    [Fact]
    public async Task AppendProviderUsageAsync_RetentionPreservesLossAndAttributionAcrossRestart()
    {
        using var fixture = new StoreFixture();
        var conversations = new InMemoryConversationStore();
        SqliteSessionStore Open() => new(fixture.ConnectionString, NullLogger<SqliteSessionStore>.Instance,
            conversations, providerUsageCapacity: 2);
        var store = Open();
        var id = SessionId.From("child::subagent::worker");
        var agent = AgentId.From("agent-a");
        await store.SaveAsync(await store.GetOrCreateAsync(id, agent));
        var options = new SimpleStreamOptions
        {
            SessionId = id.Value, UsagePurpose = ProviderUsagePurpose.Delegated,
            UsageRunId = "run-1", UsageParentSessionId = "parent"
        };
        var attempts = Enumerable.Range(0, 4).Select(i => ProviderAttemptUsage.Create(
            options with { }, "fixture", "model", ProviderAttemptOutcome.Succeeded,
            new ReportedUsage(InputIncludesCache: false, Input: i, Output: 0, CacheRead: 1))).ToArray();
        foreach (var item in attempts)
            await store.AppendProviderUsageAsync(item);
        (await Open().AppendProviderUsageAsync(attempts[3])).ShouldBe(ProviderUsageWriteResult.Duplicate);
        await Open().AppendProviderUsageAsync(attempts[2]);

        var page = await Open().ReadProviderUsageAsync(id, 10);
        page.Items.ShouldBe(new[] { attempts[3], attempts[2] });
        page.Items.ShouldAllBe(x => x.ParentSessionId == "parent" && x.RunId == "run-1"
            && x.Purpose == ProviderUsagePurpose.Delegated);
        page.Items[0].Reported.ShouldNotBeNull().PromptTokens.ShouldBe(4);
        page.EvictedCount.ShouldBe(2L);
        page.IsIncomplete.ShouldBeTrue();
        page.NextCursor.ShouldBeNull();

        await store.DeleteAsync(id);
        (await store.AppendProviderUsageAsync(attempts[0])).ShouldBe(ProviderUsageWriteResult.SessionUnavailable);
        await store.SaveAsync(await store.GetOrCreateAsync(id, agent));
        var recreated = await Open().ReadProviderUsageAsync(id, 10);
        recreated.Items.ShouldBeEmpty();
        recreated.EvictedCount.ShouldBe(0L);
        await store.AppendProviderUsageAsync(attempts[0]);
        (await store.ReadProviderUsageAsync(id, 1)).IsIncomplete.ShouldBeFalse();
        await store.RecordProviderUsageLossAsync(id, 3);
        var lost = await Open().ReadProviderUsageAsync(id, 1);
        lost.IsIncomplete.ShouldBeTrue();
        lost.LostCount.ShouldBe(3L);
        lost.EvictedCount.ShouldBe(0L);
        lost.Items.ShouldHaveSingleItem().ShouldBe(attempts[0]);
    }

    [Fact]
    public async Task AppendProviderUsageAsync_UnsafeIdentifiers_NeverReachStorageOrDiagnostics()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var id = SessionId.From("safe-session");
        await store.SaveAsync(await store.GetOrCreateAsync(id, AgentId.From("agent-a")));
        var options = new GenerationOptions
        {
            SessionId = id.Value, UsageRunId = "private-secret\nerror", UsageParentSessionId = @"C:\private-file"
        };
        var item = ProviderAttemptUsage.Create(options, "https://private-host", "../private-file",
            ProviderAttemptOutcome.Failed, null);
        item.ToString().ShouldNotContain("private-");
        JsonSerializer.Serialize(item).ShouldNotContain("private-");
        await store.AppendProviderUsageAsync(item);
        var page = await store.ReadProviderUsageAsync(id, 1);
        page.Items.ShouldHaveSingleItem().ShouldBe(item);
        page.IsIncomplete.ShouldBeTrue();
        var unsafeOwner = ProviderAttemptUsage.Create(options with { SessionId = "../private-session" },
            "fixture", "model", ProviderAttemptOutcome.Cancelled, null);
        unsafeOwner.SessionId.ShouldBeNull();
        (await store.AppendProviderUsageAsync(unsafeOwner)).ShouldBe(ProviderUsageWriteResult.SessionUnavailable);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(fixture.DatabasePath).ShouldNotBeNull()))
            System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).ShouldNotContain("private-");
    }

    [Fact]
    public async Task AppendProviderUsageAsync_ScheduledChild_PreservesStructuredOwnerOnly()
    {
        using var fixture = new StoreFixture();
        var store = fixture.CreateStore();
        var parent = $"cron:job-a:20260501121530:{Guid.NewGuid():N}";
        var owner = SessionId.ForSubAgent(parent, Guid.NewGuid().ToString("N"));
        await store.SaveAsync(await store.GetOrCreateAsync(owner, AgentId.From("agent-a")));
        var options = new GenerationOptions
        {
            SessionId = owner.Value, UsageParentSessionId = parent, UsageRunId = "sk-private-secret",
            UsagePurpose = ProviderUsagePurpose.Delegated
        };
        var item = ProviderAttemptUsage.Create(options, "fixture", "model", ProviderAttemptOutcome.Incomplete, null);
        (await store.AppendProviderUsageAsync(item)).ShouldBe(ProviderUsageWriteResult.Stored);
        var saved = (await store.ReadProviderUsageAsync(owner, 1)).Items.ShouldHaveSingleItem();
        saved.SessionId.ShouldBe(owner.Value);
        saved.ParentSessionId.ShouldBe(parent);
        saved.RunId.ShouldBeNull();
        (await store.ReadProviderUsageAsync(SessionId.From(parent), 1)).Items.ShouldBeEmpty();
    }

    private sealed class UsageProvider(LlmStream? pending = null) : IApiProvider
    {
        public string Api => "usage";

        public LlmStream StreamSimple(LlmModel model, BotNexus.Agent.Providers.Core.Models.Context context,
            SimpleStreamOptions? options = null) => Stream(model, context, options);

        public LlmStream Stream(LlmModel model, BotNexus.Agent.Providers.Core.Models.Context context,
            StreamOptions? options = null)
        {
            if (pending is not null) return pending;
            using var doc = JsonDocument.Parse("""
                {"input_tokens":20,"output_tokens":3,"input_tokens_details":{"cached_tokens":0}}
                """);
            var message = new AssistantMessage([new TextContent("private-answer")], Api, model.Provider,
                model.Id, doc.RootElement.ParseUsage(model), StopReason.Stop, null, "private-response-id", 1);
            var stream = new LlmStream();
            stream.End(message);
            return stream;
        }
    }

    internal sealed class StoreFixture : IDisposable
    {
        private readonly string _directoryPath = Path.Combine(
            Path.GetTempPath(), "botnexus-integration-sessions", Guid.NewGuid().ToString("N"));

        public StoreFixture()
        {
            Directory.CreateDirectory(_directoryPath);
            DatabasePath = Path.Combine(_directoryPath, "sessions.db");
            ConnectionString = $"Data Source={DatabasePath};Pooling=False";
        }

        public string DatabasePath { get; }
        public string ConnectionString { get; }

        public InMemoryConversationStore Conversations { get; } = new();

        public SqliteSessionStore CreateStore()
            => new(ConnectionString, NullLogger<SqliteSessionStore>.Instance, Conversations);

        public void Dispose()
        {
            SqlitePoolCleanup.ClearPoolForConnectionString(ConnectionString);
            if (Directory.Exists(_directoryPath))
                Directory.Delete(_directoryPath, recursive: true);
        }
    }
}
