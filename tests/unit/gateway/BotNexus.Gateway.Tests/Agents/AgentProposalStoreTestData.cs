using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Contracts.Agents;

namespace BotNexus.Gateway.Tests.Agents;

/// <summary>
/// Proposal fixtures shared by the in-memory unit cases and the file-backed integration cases of
/// <c>SqliteAgentProposalStoreTests</c>, so both halves persist the same complete descriptor.
/// </summary>
internal static class AgentProposalStoreTestData
{
    internal static AgentDescriptor Descriptor(string id = "metrics-analyst") => new()
    {
        AgentId = AgentId.From(id),
        DisplayName = "Metrics Analyst",
        Description = "Analyses platform telemetry",
        ModelId = "model-a",
        ApiProvider = "provider-a",
        ToolIds = ["memory_save"],
        ExtensionConfig = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["sample"] = System.Text.Json.JsonDocument.Parse("{\"enabled\":true}").RootElement.Clone(),
        },
    };

    internal static AgentProposal PendingUpdate() => new(
        Guid.NewGuid(),
        AgentProposalKind.Update,
        AgentId.From("existing-agent"),
        Descriptor("existing-agent"),
        "Update the complete descriptor",
        CitizenId.Of(AgentId.From("farnsworth")),
        new DateTimeOffset(2026, 9, 25, 3, 0, 0, TimeSpan.Zero),
        AgentProposalStatus.Pending,
        null,
        null,
        null,
        []);
}
