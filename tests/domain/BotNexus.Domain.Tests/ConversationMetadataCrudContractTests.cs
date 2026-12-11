using System.Text.Json;
using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Domain.Tests;

/// <summary>
/// Contract tests for the conversation metadata boundary planned by issue #5216.
/// </summary>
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
    public void ExplicitNull_IsPresent_WhileMissingKey_IsAbsent_AcrossCrudOperations()
    {
        var subject = new ConversationMetadataCrudSubject();

        subject.Upsert("explicit-null", value: null).ShouldBe(MetadataCrudOutcome.Created);

        subject.TryRead("explicit-null", out var explicitNull).ShouldBeTrue();
        explicitNull.ShouldBeNull();
        subject.TryRead("missing", out var missing).ShouldBeFalse();
        missing.ShouldBeNull();

        subject.Snapshot().ShouldContainKey("explicit-null");
        subject.Snapshot().ShouldNotContainKey("missing");
        subject.Update("missing", null).ShouldBe(MetadataCrudOutcome.NotFound);
        subject.Delete("missing").ShouldBe(MetadataCrudOutcome.NotFound);
        subject.Delete("explicit-null").ShouldBe(MetadataCrudOutcome.Deleted);
        subject.TryRead("explicit-null", out _).ShouldBeFalse();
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

        public IReadOnlyDictionary<string, object?> RawDictionary => _conversation.SnapshotMetadata();

        public MetadataCrudOutcome Create(string key, object? value)
            => Map(_conversation.CreateMetadata(key, value));

        public bool TryRead(string key, out object? value)
            => _conversation.TryReadMetadata(key, out value);

        public MetadataCrudOutcome Update(string key, object? value)
            => Map(_conversation.UpdateMetadata(key, value));

        public MetadataCrudOutcome Upsert(string key, object? value)
            => Map(_conversation.UpsertMetadata(key, value));

        public MetadataCrudOutcome Delete(string key)
            => Map(_conversation.DeleteMetadata(key));

        public IReadOnlyDictionary<string, object?> Snapshot()
            => _conversation.SnapshotMetadata();

        private static MetadataCrudOutcome Map(ConversationMetadataMutation outcome)
            => (MetadataCrudOutcome)outcome;
    }

}
