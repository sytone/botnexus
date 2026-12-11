using System.Text.RegularExpressions;
using Shouldly;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// Tracks direct Conversation.Metadata access while the #5216 CRUD boundary is introduced.
/// </summary>
/// <remarks>
/// This is a shrink-only inventory for the tests-first stage. Existing persistence and feature
/// callers are explicitly recorded so the guard is green before production migration. A new raw
/// conversation-metadata access must first be reviewed and added to the issue's migration plan;
/// later stages should remove entries as callers move behind the CRUD boundary.
/// </remarks>
public sealed class ConversationMetadataCrudArchitectureTests : ArchitectureTest
{
    private static readonly IReadOnlyDictionary<string, int> CurrentAccessBaseline =
        new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["domain/BotNexus.Domain/Gateway/Models/Ralph/RalphLoopMetadata.cs"] = 2,
            ["gateway/BotNexus.Gateway/Agents/AgentExchangeTurnEngine.cs"] = 3,
            ["gateway/BotNexus.Gateway.Api/Controllers/CrossWorldFederationController.cs"] = 8,
            ["gateway/BotNexus.Gateway.Api/Controllers/WebhookInboundController.cs"] = 1,
            ["gateway/BotNexus.Gateway.Conversations/SqliteConversationStore.cs"] = 2,
            ["gateway/BotNexus.Gateway/Services/ConversationAutoTitleService.cs"] = 5,
            ["gateway/BotNexus.Gateway.Webhooks/WebhookConversationProvenance.cs"] = 1
        };

    private static readonly Regex ConversationReceiverMetadataAccess = new(
        @"\b(?:conversation|Conversation|relayConversation)\.Metadata\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FederationConversationMetadataAccess = new(
        @"\b(?:conversation|Conversation|relayConversation|existing)\.Metadata\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void DirectConversationMetadataAccess_IsLimitedToReviewedBaseline_AndCannotGrow()
    {
        var sourceRoot = Repository.SourceRoot;
        var actual = EnumerateProductionSources(sourceRoot)
            .Select(path => (RelativePath: Path.GetRelativePath(sourceRoot, path).Replace('\\', '/'),
                Count: CountAccesses(Path.GetRelativePath(sourceRoot, path).Replace('\\', '/'), File.ReadAllText(path))))
            .Where(item => item.Count > 0)
            .ToDictionary(item => item.RelativePath, item => item.Count, StringComparer.Ordinal);

        var unreviewed = actual.Keys.Except(CurrentAccessBaseline.Keys, StringComparer.Ordinal).Order().ToArray();
        unreviewed.ShouldBeEmpty(
            "A new direct Conversation.Metadata access bypasses the #5216 CRUD boundary. " +
            "Review the caller and migrate it through the canonical seam instead of expanding " +
            "this baseline. Offenders:\n  " + string.Join("\n  ", unreviewed));

        var expanded = actual
            .Where(item => CurrentAccessBaseline.TryGetValue(item.Key, out var baseline) && item.Value > baseline)
            .Select(item => $"{item.Key}: {item.Value} > {CurrentAccessBaseline[item.Key]}")
            .ToArray();
        expanded.ShouldBeEmpty(
            "The direct Conversation.Metadata inventory is shrink-only; an existing caller gained " +
            "new raw accesses. Expanded entries:\n  " + string.Join("\n  ", expanded));
    }

    [Fact]
    public void BaselineEntries_Exist_AndMatchTheirRecordedAccesses()
    {
        var sourceRoot = Repository.SourceRoot;
        var stale = CurrentAccessBaseline
            .Where(item =>
            {
                var path = Path.Combine(sourceRoot, item.Key.Replace('/', Path.DirectorySeparatorChar));
                return !File.Exists(path)
                    || CountAccesses(item.Key, File.ReadAllText(path)) != item.Value;
            })
            .Select(item => item.Key)
            .Order()
            .ToArray();

        stale.ShouldBeEmpty(
            "Every baseline entry must remain an exact reviewed snapshot while the migration is " +
            "in progress. Remove an entry when its caller has moved behind CRUD. Stale entries:\n  " +
            string.Join("\n  ", stale));
    }

    [Fact]
    public void Fence_IsNotVacuous_AndDoesNotMatchUnrelatedMetadata()
    {
        ConversationReceiverMetadataAccess.IsMatch("conversation.Metadata[\"key\"] = value;").ShouldBeTrue();
        FederationConversationMetadataAccess.IsMatch("existing.Metadata[\"key\"] = value;").ShouldBeTrue();
        ConversationReceiverMetadataAccess.IsMatch("session.Metadata[\"key\"] = value;").ShouldBeFalse();
        ConversationReceiverMetadataAccess.IsMatch("message.Metadata[\"key\"] = value;").ShouldBeFalse();
    }

    private static int CountAccesses(string relativePath, string source)
    {
        var pattern = relativePath.Equals(
            "gateway/BotNexus.Gateway.Api/Controllers/CrossWorldFederationController.cs",
            StringComparison.Ordinal)
            ? FederationConversationMetadataAccess
            : ConversationReceiverMetadataAccess;
        return pattern.Matches(StripComments(source)).Count;
    }

    private static IEnumerable<string> EnumerateProductionSources(string sourceRoot)
        => Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    private static string StripComments(string source)
    {
        var withoutBlockComments = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(withoutBlockComments, @"//.*", string.Empty);
    }
}
