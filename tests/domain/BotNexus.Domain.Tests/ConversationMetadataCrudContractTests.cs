using System.Text.Json;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Domain.Tests;

/// <summary>
/// Contract tests for the conversation metadata boundary planned by issue #5216.
/// </summary>
/// <remarks>
/// The production CRUD boundary is deliberately not implemented in this stage. The test subject
/// is a compatibility adapter over a real Conversation.Metadata property so the required outcomes
/// and value-isolation rules are executable now. The next stage can replace the adapter with the
/// Conversation seam without changing these assertions.
/// </remarks>
public sealed class ConversationMetadataCrudContractTests
{
    [Fact]
    public void Create_Read_Update_And_Delete_ReportExplicitKeyOutcomes()
    {
        var subject = new ConversationMetadataCrudSubject();

        subject.Create("title", "first").ShouldBe(MetadataCrudOutcome.Created);
        subject.Create("title", "second").ShouldBe(MetadataCrudOutcome.AlreadyExists);

        subject.TryRead("title", out var createdValue).ShouldBeTrue();
        createdValue.ShouldBe("first");
        subject.Update("missing", "value").ShouldBe(MetadataCrudOutcome.NotFound);
        subject.Update("title", "second").ShouldBe(MetadataCrudOutcome.Updated);
        subject.TryRead("title", out var updatedValue).ShouldBeTrue();
        updatedValue.ShouldBe("second");

        subject.Delete("missing").ShouldBe(MetadataCrudOutcome.NotFound);
        subject.Delete("title").ShouldBe(MetadataCrudOutcome.Deleted);
        subject.TryRead("title", out _).ShouldBeFalse();
    }

    [Fact]
    public void Upsert_ReportsWhetherItCreatedOrUpdated_AndRetainsExplicitNull()
    {
        var subject = new ConversationMetadataCrudSubject();

        subject.Upsert("optional", value: null).ShouldBe(MetadataCrudOutcome.Created);
        subject.TryRead("optional", out var nullValue).ShouldBeTrue();
        nullValue.ShouldBeNull();

        subject.Upsert("optional", "present").ShouldBe(MetadataCrudOutcome.Updated);
        subject.TryRead("optional", out var presentValue).ShouldBeTrue();
        presentValue.ShouldBe("present");

        subject.Delete("optional").ShouldBe(MetadataCrudOutcome.Deleted);
        subject.TryRead("optional", out _).ShouldBeFalse();
    }

    [Fact]
    public void Keys_UseOrdinalComparison_AndEnumerationIsAStableSnapshot()
    {
        var subject = new ConversationMetadataCrudSubject();
        subject.Create("Key", 1).ShouldBe(MetadataCrudOutcome.Created);

        subject.TryRead("key", out _).ShouldBeFalse();
        subject.Update("key", 2).ShouldBe(MetadataCrudOutcome.NotFound);

        var snapshot = subject.Snapshot();
        snapshot.Keys.ShouldBe(["Key"]);
        snapshot["Key"].ShouldBe(1);
    }

    [Fact]
    public void ReadAndEnumerationSnapshots_CannotMutateNestedBackingValues()
    {
        var subject = new ConversationMetadataCrudSubject();
        var nested = new Dictionary<string, object?>
        {
            ["enabled"] = true,
            ["items"] = new List<object?> { "original" }
        };
        subject.Create("nested", nested).ShouldBe(MetadataCrudOutcome.Created);

        subject.TryRead("nested", out var readValue).ShouldBeTrue();
        var readDictionary = readValue.ShouldBeOfType<Dictionary<string, object?>>();
        readDictionary["enabled"] = false;
        readDictionary["items"].ShouldBeOfType<List<object?>>()[0] = "changed";

        var snapshot = subject.Snapshot();
        var snapshotDictionary = snapshot["nested"].ShouldBeOfType<Dictionary<string, object?>>();
        snapshotDictionary["enabled"].ShouldBeOfType<bool>().ShouldBeTrue();
        snapshotDictionary["items"].ShouldBeOfType<List<object?>>()[0].ShouldBe("original");

        snapshotDictionary["enabled"] = false;
        subject.TryRead("nested", out var secondRead).ShouldBeTrue();
        var secondReadDictionary = secondRead.ShouldBeOfType<Dictionary<string, object?>>();
        secondReadDictionary["enabled"].ShouldBeOfType<bool>().ShouldBeTrue();
        secondReadDictionary["items"].ShouldBeOfType<List<object?>>()[0].ShouldBe("original");
    }

    [Fact]
    public void JsonCompatibleValues_RoundTripWithoutChangingTheLegacyRawShape()
    {
        var subject = new ConversationMetadataCrudSubject();
        var value = new Dictionary<string, object?>
        {
            ["count"] = 3,
            ["enabled"] = true,
            ["items"] = new List<object?> { "one", 2, null }
        };

        subject.Upsert("payload", value).ShouldBe(MetadataCrudOutcome.Created);
        var json = JsonSerializer.Serialize(subject.RawDictionary);
        json.ShouldBe("{\"payload\":{\"count\":3,\"enabled\":true,\"items\":[\"one\",2,null]}}");
    }

    private enum MetadataCrudOutcome
    {
        Created,
        AlreadyExists,
        Updated,
        Deleted,
        NotFound
    }

    private sealed class ConversationMetadataCrudSubject
    {
        private readonly Conversation _conversation = new();

        public IReadOnlyDictionary<string, object?> RawDictionary => _conversation.Metadata;

        public MetadataCrudOutcome Create(string key, object? value)
        {
            if (_conversation.Metadata.ContainsKey(key))
                return MetadataCrudOutcome.AlreadyExists;

            _conversation.Metadata.Add(key, CloneValue(value));
            return MetadataCrudOutcome.Created;
        }

        public bool TryRead(string key, out object? value)
        {
            if (!_conversation.Metadata.TryGetValue(key, out var stored))
            {
                value = null;
                return false;
            }

            value = CloneValue(stored);
            return true;
        }

        public MetadataCrudOutcome Update(string key, object? value)
        {
            if (!_conversation.Metadata.ContainsKey(key))
                return MetadataCrudOutcome.NotFound;

            _conversation.Metadata[key] = CloneValue(value);
            return MetadataCrudOutcome.Updated;
        }

        public MetadataCrudOutcome Upsert(string key, object? value)
        {
            var outcome = _conversation.Metadata.ContainsKey(key)
                ? MetadataCrudOutcome.Updated
                : MetadataCrudOutcome.Created;
            _conversation.Metadata[key] = CloneValue(value);
            return outcome;
        }

        public MetadataCrudOutcome Delete(string key)
            => _conversation.Metadata.Remove(key)
                ? MetadataCrudOutcome.Deleted
                : MetadataCrudOutcome.NotFound;

        public IReadOnlyDictionary<string, object?> Snapshot()
            => _conversation.Metadata.ToDictionary(
                pair => pair.Key,
                pair => CloneValue(pair.Value),
                StringComparer.Ordinal);

        private static object? CloneValue(object? value)
            => value switch
            {
                IReadOnlyDictionary<string, object?> dictionary => dictionary.ToDictionary(
                    pair => pair.Key,
                    pair => CloneValue(pair.Value),
                    StringComparer.Ordinal),
                IEnumerable<object?> sequence => sequence.Select(CloneValue).ToList(),
                JsonElement element => element.Clone(),
                _ => value
            };
    }
}
