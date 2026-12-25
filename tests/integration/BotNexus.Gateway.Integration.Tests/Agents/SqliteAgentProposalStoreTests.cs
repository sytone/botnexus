using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Agents.Proposals;
using BotNexus.Gateway.Contracts.Agents;
using BotNexus.Gateway.Extensions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using static BotNexus.Gateway.Tests.Agents.AgentProposalStoreTestData;

namespace BotNexus.Gateway.Integration.Tests.Agents;

/// <summary>
/// File-backed proposal-store cases split from the unit-project class: they observe the database
/// file beside other files, its schema version and journal mode, or the resolved data directory.
/// </summary>
public sealed class SqliteAgentProposalStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "botnexus-agent-proposal-tests",
        Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "agent-proposals.sqlite");

    [Fact]
    public async Task CreateAsync_Reopen_PreservesCompletePendingProposal()
    {
        Directory.CreateDirectory(_directory);
        var configMarker = Path.Combine(_directory, "config.json");
        await File.WriteAllTextAsync(configMarker, "{\"unchanged\":true}");
        var proposedAt = new DateTimeOffset(2026, 9, 25, 1, 2, 3, TimeSpan.Zero);
        var proposal = new AgentProposal(
            Guid.NewGuid(),
            AgentProposalKind.Create,
            AgentId.From("metrics-analyst"),
            Descriptor(),
            "A specialist is needed",
            CitizenId.Of(AgentId.From("farnsworth")),
            proposedAt,
            AgentProposalStatus.Pending,
            null,
            null,
            null,
            []);

        await using (var store = new SqliteAgentProposalStore(DatabasePath))
            await store.CreateAsync(proposal);

        await using var reopened = new SqliteAgentProposalStore(DatabasePath);
        var persisted = await reopened.GetAsync(proposal.ProposalId);

        persisted.ShouldNotBeNull();
        persisted.ProposalId.ShouldBe(proposal.ProposalId);
        persisted.Kind.ShouldBe(proposal.Kind);
        persisted.TargetAgentId.ShouldBe(proposal.TargetAgentId);
        JsonSerializer.Serialize(persisted.ProposedDescriptor).ShouldBe(JsonSerializer.Serialize(proposal.ProposedDescriptor));
        persisted.Justification.ShouldBe(proposal.Justification);
        persisted.ProposedBy.ShouldBe(proposal.ProposedBy);
        persisted.ProposedAt.ShouldBe(proposal.ProposedAt);
        persisted.Status.ShouldBe(AgentProposalStatus.Pending);
        persisted.ReviewHistory.ShouldBeEmpty();
        persisted.ProposedDescriptor.ExtensionConfig["sample"].GetProperty("enabled").GetBoolean().ShouldBeTrue();
        (await File.ReadAllTextAsync(configMarker)).ShouldBe("{\"unchanged\":true}");
    }

    [Fact]
    public async Task CreateAsync_UsesVersionedSchemaAndFilesystemAwareWal()
    {
        var proposal = PendingUpdate();
        await using (var store = new SqliteAgentProposalStore(DatabasePath))
            await store.CreateAsync(proposal);

        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
        await connection.OpenAsync();

        await using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Convert.ToInt32(await version.ExecuteScalarAsync()).ShouldBe(SqliteAgentProposalStore.CurrentSchemaVersion);

        await using var journal = connection.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode;";
        (await journal.ExecuteScalarAsync()).ShouldBe("wal");

    }

    [Fact]
    public void AddBotNexusGateway_RegistersProposalStoreInWritableDataDirectory()
    {
        var dataDirectory = Path.Combine(_directory, "data");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new BotNexus.Gateway.Configuration.BotNexusHome(
            new System.IO.Abstractions.FileSystem(),
            Path.Combine(_directory, "home"),
            dataDirectory));

        services.AddBotNexusGateway();

        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IAgentProposalStore>();
        var sqlite = store.ShouldBeOfType<SqliteAgentProposalStore>();
        Path.GetFullPath(sqlite.DatabasePath).ShouldBe(
            Path.GetFullPath(Path.Combine(dataDirectory, "agent-proposals.sqlite")));
    }

    [Fact]
    public async Task VersionOnePopulatedDatabase_MigratesWithoutLosingProposalOrReview()
    {
        Directory.CreateDirectory(_directory);
        var proposal = PendingUpdate();
        var descriptorJson = JsonSerializer.Serialize(proposal.ProposedDescriptor);
        var proposerJson = JsonSerializer.Serialize(proposal.ProposedBy);
        var reviewer = CitizenId.Of(UserId.From("migration-reviewer"));
        var reviewerJson = JsonSerializer.Serialize(reviewer);
        var reviewedAt = new DateTimeOffset(2026, 9, 25, 8, 0, 0, TimeSpan.Zero);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA user_version = 1;
                CREATE TABLE store_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO store_meta(key, value) VALUES ('schema_version', '1');
                CREATE TABLE agent_proposal (
                    proposal_id TEXT PRIMARY KEY, kind TEXT NOT NULL, target_agent_id TEXT NOT NULL,
                    proposed_descriptor_json TEXT NOT NULL, justification TEXT NOT NULL,
                    proposed_by_json TEXT NOT NULL, proposed_at TEXT NOT NULL, status TEXT NOT NULL,
                    reviewed_by_json TEXT NULL, review_reason TEXT NULL, reviewed_at TEXT NULL);
                CREATE TABLE agent_proposal_review (
                    review_id INTEGER PRIMARY KEY AUTOINCREMENT, proposal_id TEXT NOT NULL,
                    status TEXT NOT NULL, reviewer_json TEXT NOT NULL, reason TEXT NULL, reviewed_at TEXT NOT NULL);
                INSERT INTO agent_proposal VALUES ($id, 'update', $target, $descriptor, $justification,
                    $proposer, $proposedAt, 'approved', $reviewer, $reason, $reviewedAt);
                INSERT INTO agent_proposal_review (proposal_id, status, reviewer_json, reason, reviewed_at)
                    VALUES ($id, 'approved', $reviewer, $reason, $reviewedAt);
                """;
            command.Parameters.AddWithValue("$id", proposal.ProposalId.ToString("D"));
            command.Parameters.AddWithValue("$target", proposal.TargetAgentId.Value);
            command.Parameters.AddWithValue("$descriptor", descriptorJson);
            command.Parameters.AddWithValue("$justification", proposal.Justification);
            command.Parameters.AddWithValue("$proposer", proposerJson);
            command.Parameters.AddWithValue("$proposedAt", proposal.ProposedAt.ToUniversalTime().ToString("O"));
            command.Parameters.AddWithValue("$reviewer", reviewerJson);
            command.Parameters.AddWithValue("$reason", "migration evidence");
            command.Parameters.AddWithValue("$reviewedAt", reviewedAt.ToUniversalTime().ToString("O"));
            await command.ExecuteNonQueryAsync();
        }

        await using var store = new SqliteAgentProposalStore(DatabasePath);
        var migrated = await store.GetAsync(proposal.ProposalId);

        migrated.ShouldNotBeNull();
        migrated.ProposedDescriptor.DisplayName.ShouldBe(proposal.ProposedDescriptor.DisplayName);
        migrated.ProposedBy.ShouldBe(proposal.ProposedBy);
        migrated.ReviewedBy.ShouldBe(reviewer);
        migrated.ReviewReason.ShouldBe("migration evidence");
        migrated.ReviewHistory.ShouldHaveSingleItem().Reviewer.ShouldBe(reviewer);
        migrated.ApplicationStatus.ShouldBe(AgentProposalApplicationStatus.Pending);
        migrated.ApplicationAttempts.ShouldBe(0);
    }

    public void Dispose()
    {
        SqlitePoolCleanup.ClearPoolFor(DatabasePath);
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
