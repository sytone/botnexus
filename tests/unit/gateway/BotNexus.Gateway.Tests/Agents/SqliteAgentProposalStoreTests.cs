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

namespace BotNexus.Gateway.Tests.Agents;

public sealed class SqliteAgentProposalStoreTests : IDisposable
{
    private readonly InMemorySqliteDatabase _db = new();

    private string DatabasePath => _db.DataSource;

    [Fact]
    public async Task ReviewAsync_Reopen_PreservesFirstDecisionAndAppendOnlyHistory()
    {
        var proposal = PendingUpdate();
        var reviewedAt = new DateTimeOffset(2026, 9, 25, 4, 5, 6, TimeSpan.Zero);
        var reviewer = CitizenId.Of(UserId.From("admin"));

        await using (var store = new SqliteAgentProposalStore(DatabasePath))
        {
            await store.CreateAsync(proposal);
            var result = await store.ReviewAsync(
                proposal.ProposalId,
                AgentProposalStatus.Approved,
                reviewer,
                "Approved after review",
                reviewedAt);

            result.Outcome.ShouldBe(AgentProposalReviewOutcome.Applied);
        }

        await using var reopened = new SqliteAgentProposalStore(DatabasePath);
        var persisted = await reopened.GetAsync(proposal.ProposalId);

        persisted.ShouldNotBeNull();
        persisted.Status.ShouldBe(AgentProposalStatus.Approved);
        persisted.ReviewedBy.ShouldBe(reviewer);
        persisted.ReviewReason.ShouldBe("Approved after review");
        persisted.ReviewedAt.ShouldBe(reviewedAt);
        var history = persisted.ReviewHistory.ShouldHaveSingleItem();
        history.Status.ShouldBe(AgentProposalStatus.Approved);
        history.Reviewer.ShouldBe(reviewer);
        history.Reason.ShouldBe("Approved after review");
        history.ReviewedAt.ShouldBe(reviewedAt);
    }

    [Fact]
    public async Task GetAsync_ReadsLegacyContextFromPersistedSqliteProposal()
    {
        var proposal = PendingUpdate();
        await using var store = new SqliteAgentProposalStore(DatabasePath);
        await store.CreateAsync(proposal);
        var descriptor = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            proposal.ProposedDescriptor, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .ShouldNotBeNull().AsObject();
        descriptor.Remove("systemContext");
        descriptor["systemPrompt"] = "Legacy persisted instructions.";

        await using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE agent_proposal SET proposed_descriptor_json = $descriptor";
        command.Parameters.AddWithValue("$descriptor", descriptor.ToJsonString());
        (await command.ExecuteNonQueryAsync()).ShouldBe(1);

        var loaded = (await store.GetAsync(proposal.ProposalId)).ShouldNotBeNull();
        loaded.ProposedDescriptor.SystemContext.ShouldBe("Legacy persisted instructions.");
    }

    [Fact]
    public async Task ReviewAsync_ConcurrentOpposingDecisions_FirstDecisionWins()
    {
        var proposal = PendingUpdate();
        await using var first = new SqliteAgentProposalStore(DatabasePath);
        await using var second = new SqliteAgentProposalStore(DatabasePath);
        await first.CreateAsync(proposal);
        (await second.GetAsync(proposal.ProposalId)).ShouldNotBeNull();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewerA = CitizenId.Of(UserId.From("reviewer-a"));
        var reviewerB = CitizenId.Of(UserId.From("reviewer-b"));
        var atA = new DateTimeOffset(2026, 9, 25, 5, 0, 0, TimeSpan.Zero);
        var atB = atA.AddSeconds(1);

        async Task<AgentProposalReviewResult> ReviewAsync(
            SqliteAgentProposalStore store,
            AgentProposalStatus status,
            CitizenId reviewer,
            string reason,
            DateTimeOffset reviewedAt)
        {
            await start.Task;
            return await store.ReviewAsync(proposal.ProposalId, status, reviewer, reason, reviewedAt);
        }

        var approve = ReviewAsync(first, AgentProposalStatus.Approved, reviewerA, "approve", atA);
        var reject = ReviewAsync(second, AgentProposalStatus.Rejected, reviewerB, "reject", atB);
        start.SetResult();
        var results = await Task.WhenAll(approve, reject);

        results.Count(result => result.Outcome == AgentProposalReviewOutcome.Applied).ShouldBe(1);
        results.Count(result => result.Outcome == AgentProposalReviewOutcome.AlreadyReviewed).ShouldBe(1);

        await using var reopened = new SqliteAgentProposalStore(DatabasePath);
        var persisted = await reopened.GetAsync(proposal.ProposalId);
        persisted.ShouldNotBeNull();
        var winningResult = results.Single(result => result.Outcome == AgentProposalReviewOutcome.Applied);
        winningResult.Proposal.ShouldNotBeNull();
        persisted.Status.ShouldBe(winningResult.Proposal.Status);
        persisted.ReviewedBy.ShouldBe(winningResult.Proposal.ReviewedBy);
        persisted.ReviewReason.ShouldBe(winningResult.Proposal.ReviewReason);
        persisted.ReviewedAt.ShouldBe(winningResult.Proposal.ReviewedAt);
        persisted.ReviewHistory.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ReviewAsync_RepeatedDecision_CannotOverwriteFirstDecision()
    {
        var proposal = PendingUpdate();
        await using var store = new SqliteAgentProposalStore(DatabasePath);
        await store.CreateAsync(proposal);

        var first = await store.ReviewAsync(
            proposal.ProposalId,
            AgentProposalStatus.Rejected,
            CitizenId.Of(UserId.From("first-reviewer")),
            "first reason",
            new DateTimeOffset(2026, 9, 25, 6, 0, 0, TimeSpan.Zero));
        var repeated = await store.ReviewAsync(
            proposal.ProposalId,
            AgentProposalStatus.Approved,
            CitizenId.Of(UserId.From("second-reviewer")),
            "replacement reason",
            new DateTimeOffset(2026, 9, 25, 6, 1, 0, TimeSpan.Zero));

        first.Outcome.ShouldBe(AgentProposalReviewOutcome.Applied);
        repeated.Outcome.ShouldBe(AgentProposalReviewOutcome.AlreadyReviewed);
        repeated.Proposal.ShouldNotBeNull();
        repeated.Proposal.Status.ShouldBe(AgentProposalStatus.Rejected);
        repeated.Proposal.ReviewedBy.ShouldBe(CitizenId.Of(UserId.From("first-reviewer")));
        repeated.Proposal.ReviewReason.ShouldBe("first reason");
        repeated.Proposal.ReviewHistory.ShouldHaveSingleItem();
    }

    [Fact]
    public void StoreConstructor_HasNoRegistryOrConfigurationDependency()
    {
        var parameters = typeof(SqliteAgentProposalStore).GetConstructors().ShouldHaveSingleItem().GetParameters();

        parameters.Select(parameter => parameter.ParameterType.FullName).ShouldNotContain(
            "BotNexus.Gateway.Abstractions.Agents.IAgentRegistry");
        parameters.ShouldAllBe(parameter =>
            !parameter.ParameterType.Name.Contains("ConfigurationWriter", StringComparison.Ordinal)
            && !parameter.ParameterType.Name.Contains("ConfigStore", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyingAttempt_RequiresEvidenceReconciliationAndNeverBlindlyReclaims()
    {
        var proposal = PendingUpdate();
        await using var store = new SqliteAgentProposalStore(DatabasePath);
        await store.CreateAsync(proposal);
        await store.ReviewAsync(proposal.ProposalId, AgentProposalStatus.Approved,
            CitizenId.Of(UserId.From("reviewer")), null, DateTimeOffset.UtcNow);
        (await store.TryBeginApplicationAsync(proposal.ProposalId)).Outcome.ShouldBe(AgentProposalApplicationClaimOutcome.Claimed);

        (await store.TryBeginApplicationAsync(proposal.ProposalId)).Outcome.ShouldBe(AgentProposalApplicationClaimOutcome.NotClaimed);
        var reconciled = await store.ReconcileApplicationAsync(
            proposal.ProposalId, AgentProposalReconciliationDecision.NotApplied,
            CitizenId.Of(UserId.From("operator")), "config and registry verified absent", DateTimeOffset.UtcNow);

        reconciled.Outcome.ShouldBe(AgentProposalReconciliationOutcome.Reconciled);
        reconciled.Proposal.ShouldNotBeNull();
        reconciled.Proposal.ApplicationStatus.ShouldBe(AgentProposalApplicationStatus.ReconciledNotApplied);
        var evidence = reconciled.Proposal.ApplicationError;
        evidence.ShouldNotBeNull();
        evidence.ShouldContain("config and registry verified absent");
        (await store.TryBeginApplicationAsync(proposal.ProposalId)).Outcome.ShouldBe(AgentProposalApplicationClaimOutcome.Claimed);
    }

    public void Dispose() => _db.Dispose();
}
