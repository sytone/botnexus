using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Quality ratchet: a type that holds a secret as a <c>string</c> must not print or serialise it.
/// <list type="number">
///   <item><description>A <c>record</c> / <c>record struct</c> with a public secret-named string
///   member must override <c>PrintMembers</c> or <c>ToString</c>, because the compiler-generated
///   <c>ToString</c> prints every public property into logs, exception messages and
///   interpolated strings. Frozen in <c>SecretPrintingBaseline.baseline</c>.</description></item>
///   <item><description>A JSON-serialised type must mark such a member <c>[JsonIgnore]</c>.
///   Persistence DTOs whose job is to store or transmit the value are listed, each with its
///   reason, in <c>SecretSerialisationBaseline.baseline</c>.</description></item>
/// </list>
/// Both baselines may only shrink.
/// </summary>
/// <remarks>
/// Secret names are matched word by word (<see cref="SecretMemberName"/>): <c>Token</c>,
/// <c>Secret</c>, <c>Password</c>, <c>ApiKey</c>, <c>Credential</c> and their compounds, minus
/// metadata (<c>TokenCount</c>, <c>MaxTokens</c>, <c>SecretName</c>, <c>ApiKeyEnvVar</c>) and
/// opaque coordination tokens (<c>FencingToken</c>, <c>ConcurrencyToken</c>). Only
/// <c>string</c> members count: <see cref="BotNexus.Domain.Security.Secret"/> already redacts
/// itself, and <c>CancellationToken</c> or <c>TokenUsage</c> are not strings. The source scan is
/// the gate; a runtime check constructs every loaded record that keeps the generated printer and
/// proves the scan saw each one that actually leaks.
/// </remarks>
public sealed class SecretPrintingRatchetArchitectureTests : ArchitectureTest
{
    private const string PrintingBaselineFileName = "SecretPrintingBaseline.baseline";
    private const string SerialisationBaselineFileName = "SecretSerialisationBaseline.baseline";
    private const string PrintingRule = "Records with a secret-named string member must not use the compiler-generated ToString.";
    private const string SerialisationRule = "Secret-named string members of JSON-serialised types must be [JsonIgnore].";
    private const string Sentinel = "sentinel-secret-7d1f0c";

    private static readonly Lazy<SourceTypeIndex> ProductionIndex = new(() =>
        new SourceTypeIndex(QualityRatchet.ProductionSources.Select(file => file.Root).ToList()));

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlySet<string>>> ProductionMembers = new(() =>
        SecretPrintingDetector.ExistingMembers(ProductionIndex.Value));

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>>> Printed = new(() =>
    {
        var custom = SecretPrintingDetector.RecordsWithCustomPrinting(ProductionIndex.Value);
        return QualityRatchet.ScanProduction(root => SecretPrintingDetector.FindPrintedSecrets(root, custom, ProductionMembers.Value));
    });

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>>> Serialised = new(() =>
    {
        var serialised = SecretPrintingDetector.JsonSerialisedTypes(ProductionIndex.Value, ProductionMembers.Value);
        return QualityRatchet.ScanProduction(root => SecretPrintingDetector.FindSerialisedSecrets(root, serialised, ProductionMembers.Value));
    });

    /// <summary>Upward direction for printing: no file may gain a record that prints a secret.</summary>
    [Fact]
    public void SecretBearingRecords_AddNoGeneratedToStringPrinting() =>
        QualityRatchet.ShouldNotRegress(
            ShrinkOnlyBaseline.Load(PrintingBaselineFileName, requireReason: false),
            Printed.Value,
            PrintingRule,
            "The generated ToString prints every public property, so the secret reaches logs, exception messages and interpolated strings.",
            "Carry the value as BotNexus.Domain.Security.Secret, or override PrintMembers to omit it (see Secret.cs), or make it a non-public member.");

    /// <summary>Downward direction for printing.</summary>
    [Fact]
    public void SecretPrintingBaseline_HasNoStaleEntries() =>
        QualityRatchet.ShouldHaveNoStaleEntries(
            ShrinkOnlyBaseline.Load(PrintingBaselineFileName, requireReason: false), Printed.Value, Repository, PrintingRule);

    /// <summary>Upward direction for serialisation: no file may gain a serialised secret.</summary>
    [Fact]
    public void JsonSerialisedTypes_AddNoUnignoredSecretMembers() =>
        QualityRatchet.ShouldNotRegress(
            ShrinkOnlyBaseline.Load(SerialisationBaselineFileName, requireReason: true),
            Serialised.Value,
            SerialisationRule,
            "A serialised secret is written to every API response, file or log the type is serialised into.",
            "Add [JsonIgnore] (or [property: JsonIgnore] on a positional record parameter), or carry the value as BotNexus.Domain.Security.Secret with an explicit converter at the persistence boundary.");

    /// <summary>Downward direction for serialisation.</summary>
    [Fact]
    public void SecretSerialisationBaseline_HasNoStaleEntries() =>
        QualityRatchet.ShouldHaveNoStaleEntries(
            ShrinkOnlyBaseline.Load(SerialisationBaselineFileName, requireReason: true), Serialised.Value, Repository, SerialisationRule);

    /// <summary>
    /// Runtime proof for the source scan: every loaded BotNexus record that keeps the generated
    /// printer is constructed with a sentinel in each secret-named string property, and every one
    /// whose <c>ToString</c> prints the sentinel must be a source finding.
    /// </summary>
    [Fact]
    public void LoadedRecordsThatPrintSecretsAtRuntime_AreAllSourceFindings()
    {
        var sourceFindings = Printed.Value.Values
            .SelectMany(sites => sites)
            .Select(site => site.Detail[..site.Detail.IndexOf(' ', StringComparison.Ordinal)])
            .ToHashSet(StringComparer.Ordinal);

        var generatedPrinters = 0;
        var missed = new List<string>();
        foreach (var type in LoadedBotNexusTypes().Where(UsesGeneratedPrinter))
        {
            generatedPrinters++;
            foreach (var property in SecretStringProperties(type))
            {
                if (!TryPrintWithSentinel(type, property, out var printed))
                    continue;

                var name = $"{RuntimeQualifiedName(property.DeclaringType ?? type)}.{property.Name}";
                if (printed.Contains(Sentinel, StringComparison.Ordinal) && !sourceFindings.Contains(name))
                    missed.Add($"{type.Assembly.GetName().Name}: {RuntimeQualifiedName(type)} prints {name}");
            }
        }

        // Discovery, not leaks, proves the probe ran: production reaching zero secret-printing
        // records is the ratchet's goal. The seeded fixture test below proves a leak is detected.
        generatedPrinters.ShouldBeGreaterThan(0, "the runtime probe found no record with a generated printer; it would pass vacuously.");
        missed.ShouldBeEmpty(QualityRatchet.Message(
            PrintingRule,
            "These records print a secret at runtime but the source scan did not see them, so the gate would let new ones through.",
            "Fix SecretPrintingDetector so it recognises the declaration shape of each listed record.",
            missed));
    }

    /// <summary>Non-vacuity at runtime: the generated printer leaks, a PrintMembers override does not.</summary>
    [Fact]
    public void RuntimeProbe_SeesGeneratedPrinterLeak_AndRespectsPrintMembersOverride()
    {
        var leakyProperty = typeof(LeakyCredentialFixture).GetProperty(nameof(LeakyCredentialFixture.ApiKey));
        leakyProperty.ShouldNotBeNull();
        TryPrintWithSentinel(typeof(LeakyCredentialFixture), leakyProperty, out var leaky).ShouldBeTrue();
        leaky.ShouldContain(Sentinel);

        SecretStringProperties(typeof(RedactedCredentialFixture)).ShouldBeEmpty(
            "a record with a PrintMembers override is not a generated printer and must not be probed.");
        new RedactedCredentialFixture("user", Sentinel).ToString().ShouldNotContain(Sentinel);

        var inherited = SecretStringProperties(typeof(DerivedFromRedactedToStringFixture)).ShouldHaveSingleItem();
        TryPrintWithSentinel(typeof(DerivedFromRedactedToStringFixture), inherited, out var derived).ShouldBeTrue();
        derived.ShouldContain(Sentinel, customMessage: "a base ToString override does not redact what a derived record's generated printer prints.");
    }

    /// <summary>
    /// The runtime cross-check compares qualified identities: same-named records in different
    /// namespaces produce distinct source and runtime names, and each side spells them the same.
    /// </summary>
    [Fact]
    public void RuntimeProbe_AndSourceScan_AgreeOnQualifiedRecordNames()
    {
        var sourceNames = FindPrinted($$"""
            namespace {{typeof(Fixtures.A.SameNamedFixture).Namespace}} { public sealed record SameNamedFixture(string ApiKey); }
            namespace {{typeof(Fixtures.B.SameNamedFixture).Namespace}} { public sealed record SameNamedFixture(string ApiKey); }
            """).Select(site => site.Detail[..site.Detail.IndexOf(' ', StringComparison.Ordinal)]);

        sourceNames.ShouldBe(
            [
                $"{RuntimeQualifiedName(typeof(Fixtures.A.SameNamedFixture))}.ApiKey",
                $"{RuntimeQualifiedName(typeof(Fixtures.B.SameNamedFixture))}.ApiKey",
            ],
            ignoreOrder: true);
    }

    /// <summary>Non-vacuity for names: secrets are recognised and metadata about them is not.</summary>
    [Theory]
    [InlineData("ApiKey", true)]
    [InlineData("API_KEY", true)]
    [InlineData("AccessToken", true)]
    [InlineData("RefreshToken", true)]
    [InlineData("Token", true)]
    [InlineData("ClientSecret", true)]
    [InlineData("WebhookSecretToken", true)]
    [InlineData("Password", true)]
    [InlineData("Credential", true)]
    [InlineData("SecretKey", true)]
    [InlineData("TokenCount", false)]
    [InlineData("MaxTokens", false)]
    [InlineData("InputTokens", false)]
    [InlineData("TokenUsage", false)]
    [InlineData("CancellationToken", false)]
    [InlineData("FencingToken", false)]
    [InlineData("ConcurrencyToken", false)]
    [InlineData("SecretName", false)]
    [InlineData("ApiKeyEnvVar", false)]
    [InlineData("CredentialId", false)]
    [InlineData("TokenEndpoint", false)]
    [InlineData("PasswordHash", false)]
    [InlineData("Name", false)]
    public void SecretMemberName_SeparatesSecretsFromMetadata(string name, bool expected) =>
        SecretMemberName.IsSecret(name).ShouldBe(expected, name);

    /// <summary>Non-vacuity for rule 1a: seeded leaking records are flagged; redacted or non-public ones are not.</summary>
    [Fact]
    public void PrintingDetector_FlagsSeededRecords_AndHonoursCustomPrinting()
    {
        FindPrinted("public sealed record R(string User, string ApiKey);").Count.ShouldBe(1);
        FindPrinted("public readonly record struct R(string? AccessToken, string? RefreshToken);").Count.ShouldBe(2);
        FindPrinted("public sealed record R { public required string Password { get; init; } }").Count.ShouldBe(1);
        FindPrinted("public sealed record R { public string Secret; }").Count.ShouldBe(1);

        FindPrinted("public sealed record R(string ApiKey) { private bool PrintMembers(System.Text.StringBuilder b) => false; }").ShouldBeEmpty();
        FindPrinted("public sealed record R(string ApiKey) { public override string ToString() => \"R\"; }").ShouldBeEmpty();
        FindPrinted("""
            namespace N { public sealed partial record R(string ApiKey); }
            namespace N { public sealed partial record R { private bool PrintMembers(System.Text.StringBuilder b) => false; } }
            """).ShouldBeEmpty();
        FindPrinted("public sealed record R(Secret ApiKey, int TokenCount, CancellationToken CancellationToken);").ShouldBeEmpty();
        FindPrinted("public sealed record R { internal string ApiKey { get; init; } = \"\"; }").ShouldBeEmpty();
        FindPrinted("public sealed class C { public string ApiKey { get; set; } }").ShouldBeEmpty();

        // Only the compiler's PrintMembers(StringBuilder) slot replaces the generated printer.
        FindPrinted("public sealed record R(string ApiKey) { public void PrintMembers() { } }").Count.ShouldBe(1);
        FindPrinted("public sealed record R(string ApiKey) { private static bool PrintMembers(System.Text.StringBuilder b) => false; }").Count.ShouldBe(1);

        // An unsealed base's ToString override does not stop a derived record's generated
        // PrintMembers from printing the inherited secret; a sealed override does.
        FindPrinted("""
            public record Base(string ApiKey) { public override string ToString() => "Base"; }
            public sealed record Derived(string User) : Base("k");
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Base.ApiKey");
        FindPrinted("public record Base(string ApiKey) { public sealed override string ToString() => \"Base\"; }").ShouldBeEmpty();

        // A sealed ToString anywhere up the base-record chain is the ToString derived records use.
        FindPrinted(
            "namespace N { public abstract record Root { public sealed override string ToString() => \"Root\"; } }",
            "namespace N { public record Middle : Root; public sealed record Leaf(string ApiKey) : Middle; }").ShouldBeEmpty();
        FindPrinted("""
            public abstract record Root { public override string ToString() => "Root"; }
            public sealed record Leaf(string ApiKey) : Root;
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Leaf.ApiKey");

        // A positional parameter redeclared in another partial is one member, reported once.
        FindPrinted(
            "namespace N { public partial record R(string ApiKey); }",
            "namespace N { public partial record R { public string ApiKey { get; init; } = ApiKey; } }").ShouldHaveSingleItem();
        FindPrinted(
            "namespace N { public partial record R(string ApiKey); }",
            "namespace N { public partial record R { private string ApiKey { get; init; } = ApiKey; } }").ShouldBeEmpty();

        // A local base shadows an imported one of the same name; an unrelated imported sealed
        // printer cannot exempt the record.
        FindPrinted(
            "namespace Safe { public abstract record Base { public sealed override string ToString() => \"Safe\"; } }",
            "using Safe; namespace App { public abstract record Base; public sealed record Child(string ApiKey) : Base; }")
            .ShouldHaveSingleItem().Detail.ShouldStartWith("App.Child.ApiKey");

        // Base and Base<T> are different types: one's sealed printer does not cover the other's children.
        FindPrinted("""
            public abstract record Base { public sealed override string ToString() => "Base"; }
            public abstract record Base<T>;
            public sealed record Child(string ApiKey) : Base<int>;
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Child.ApiKey");
        FindPrinted("""
            public sealed class Outer { public sealed record R(string ApiKey) { private bool PrintMembers(System.Text.StringBuilder b) => false; } }
            public sealed class Outer<T> { public sealed record R(string ApiKey); }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Outer`1.R.ApiKey");

        // A positional parameter matching an inherited property reuses it, so the base's printer decides.
        FindPrinted("""
            public abstract record Base(string ApiKey) { protected virtual bool PrintMembers(System.Text.StringBuilder b) => false; }
            public sealed record Derived(string ApiKey) : Base(ApiKey);
            """).ShouldBeEmpty();
    }

    /// <summary>Non-vacuity for rule 1b: seeded serialised secrets are flagged; ignored or unserialised ones are not.</summary>
    [Fact]
    public void SerialisationDetector_FlagsSeededJsonTypes_AndHonoursJsonIgnore()
    {
        FindSerialised("public sealed class C { [JsonPropertyName(\"apiKey\")] public string? ApiKey { get; set; } }").Count.ShouldBe(1);
        FindSerialised("""
            [JsonSerializable(typeof(Root))] internal partial class Ctx : JsonSerializerContext { }
            public sealed class Root { public Section? Section { get; set; } }
            public sealed class Section { public string? Password { get; set; } }
            """).Count.ShouldBe(1);
        FindSerialised("""
            public sealed record Payload(string Token);
            public static class Use { public static Payload? Read(string s) => JsonSerializer.Deserialize<Payload>(s); }
            """).Count.ShouldBe(1);

        FindSerialised("public sealed class C { [JsonIgnore] public string? ApiKey { get; set; } [JsonPropertyName(\"n\")] public string? Name { get; set; } }").ShouldBeEmpty();
        FindSerialised("""
            public sealed record Payload([property: JsonIgnore] string Token, int TokenCount);
            public static class Use { public static Payload? Read(string s) => JsonSerializer.Deserialize<Payload>(s); }
            """).ShouldBeEmpty();
        FindSerialised("public sealed class NotSerialised { public string? ApiKey { get; set; } }").ShouldBeEmpty();
    }

    /// <summary>
    /// Non-vacuity for the serialisation graph: inferred payloads and inherited members are found;
    /// same-named types and members ignored for writing do not leak into the graph.
    /// </summary>
    [Fact]
    public void SerialisationDetector_FollowsTheRealPayloadGraph()
    {
        FindSerialised("""
            public sealed class Payload { public string? ApiKey { get; set; } }
            public static class Use { public static string Write(Payload payload) => JsonSerializer.Serialize(payload); }
            """).Count.ShouldBe(1);
        FindSerialised("""
            public sealed class Body { public string? Password { get; set; } }
            public static class Use { public static Task Post(HttpClient client) { var body = new Body(); return client.PostAsJsonAsync("u", body); } }
            """).Count.ShouldBe(1);
        FindSerialised("""
            public class Base { public string? ApiKey { get; set; } }
            public sealed class Derived : Base { public int Count { get; set; } }
            public static class Use { public static Derived? Read(string s) => JsonSerializer.Deserialize<Derived>(s); }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Base.ApiKey");

        FindSerialised("""
            namespace A { [JsonSerializable(typeof(Payload))] internal partial class Ctx : JsonSerializerContext { } public sealed class Payload { public int Count { get; set; } } }
            namespace B { public sealed class Payload { public string? ApiKey { get; set; } } }
            namespace C { [JsonSerializable(typeof(A.Payload))] internal partial class Ctx : JsonSerializerContext { } }
            """).ShouldBeEmpty();
        FindSerialised("""
            public sealed class Root { [JsonPropertyName("n")] public string? Name { get; set; } [JsonIgnore] public Credentials? Credentials { get; init; } }
            public sealed class Credentials { public string? Password { get; set; } }
            """).ShouldBeEmpty();

        // Polymorphic derived types and serializer-visible fields are part of the payload.
        FindSerialised("""
            [JsonDerivedType(typeof(Keyed), "keyed")] public class Auth { }
            public sealed class Keyed : Auth { public string? ApiKey { get; set; } }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Keyed.ApiKey");
        FindSerialised("""
            public sealed class Root { [JsonPropertyName("n")] public string? Name { get; set; } [JsonInclude] internal Credentials Credentials = new(); }
            public sealed class Credentials { public string? Password { get; set; } }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Credentials.Password");
        FindSerialised("""
            public sealed class Root { [JsonPropertyName("n")] public string? Name { get; set; } [JsonIgnore] public Credentials Credentials = new(); }
            public sealed class Credentials { public string? Password { get; set; } }
            """).ShouldBeEmpty();

        // JsonContent.Create in both forms; an unrelated call's named "value" argument is not a payload.
        FindSerialised("""
            public sealed class Body { public string? Token { get; set; } }
            public static class Use { public static HttpContent Make(Body body) => JsonContent.Create<Body>(body); }
            """).Count.ShouldBe(1);
        FindSerialised("""
            public sealed class Body { public string? Token { get; set; } }
            public static class Use { public static HttpContent Make() => JsonContent.Create(inputValue: new Body()); }
            """).Count.ShouldBe(1);
        FindSerialised("""
            public sealed class Credentials { public string? Password { get; set; } }
            public static class Use { public static void Run() => Consume(value: new Credentials()); static void Consume(Credentials value) { } }
            """).ShouldBeEmpty();

        // A using alias names the type it targets.
        FindSerialised(
            "namespace N { public sealed class Payload { public string? ApiKey { get; set; } } }",
            "namespace M { public sealed class Payload { public string? ApiKey { get; set; } } }",
            """
            using P = N.Payload;
            public static class Use { public static string Write(P payload) => JsonSerializer.Serialize(payload); }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("N.Payload.ApiKey");

        // Interfaces can own polymorphism metadata and be the declared payload type.
        FindSerialised("""
            [JsonDerivedType(typeof(Keyed), "keyed")] public interface IAuth { }
            public sealed class Keyed : IAuth { public string? ApiKey { get; set; } }
            public static class Use { public static string Write(IAuth auth) => JsonSerializer.Serialize<IAuth>(auth); }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Keyed.ApiKey");

        // A namespace alias qualifier selects the aliased namespace over a same-named local type.
        FindSerialised(
            "namespace N { public sealed class Payload { public string? ApiKey { get; set; } } }",
            """
            using Wire = N;
            namespace App
            {
                public sealed class Payload { public int Count { get; set; } }
                public static class Use { public static Wire::Payload? Read(string s) => JsonSerializer.Deserialize<Wire::Payload>(s); }
            }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("N.Payload.ApiKey");

        // Payload and Payload<T> are different types.
        FindSerialised("""
            public sealed class Payload { public string? ApiKey { get; set; } }
            public sealed class Payload<T> { public T? Value { get; set; } }
            public static class Use { public static Payload<int>? Read(string s) => JsonSerializer.Deserialize<Payload<int>>(s); }
            """).ShouldBeEmpty();

        // A positional member redeclared with [JsonIgnore] keeps its type out of the graph.
        FindSerialised("""
            public sealed record Root(Credentials Credentials) { [JsonIgnore] public Credentials Credentials { get; init; } = Credentials; }
            public sealed class Credentials { public string? Password { get; set; } }
            public static class Use { public static Root? Read(string s) => JsonSerializer.Deserialize<Root>(s); }
            """).ShouldBeEmpty();

        // A positional parameter reusing an inherited [JsonIgnore] property is not a new member.
        FindSerialised("""
            public abstract record Base { [JsonIgnore] public string ApiKey { get; init; } = ""; }
            public sealed record Derived(string ApiKey) : Base;
            public static class Use { public static Derived? Read(string s) => JsonSerializer.Deserialize<Derived>(s); }
            """).ShouldBeEmpty();

        // A local declared in a block that has closed does not shadow the field it reuses the name of.
        FindSerialised("""
            public sealed class Credentials { public string? Password { get; set; } }
            public sealed class Other { public int Count { get; set; } }
            public sealed class Use
            {
                private readonly Credentials payload = new();
                public string Write() { { var payload = new Other(); _ = payload; } return JsonSerializer.Serialize(payload); }
            }
            """).ShouldHaveSingleItem().Detail.ShouldStartWith("Credentials.Password");
    }

    /// <summary>Non-vacuity for <c>[JsonIgnore]</c>: only an unconditional ignore on the property itself exempts a secret.</summary>
    [Fact]
    public void SerialisationDetector_RequiresAnEffectiveJsonIgnore()
    {
        FindSerialised("public sealed class C { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ApiKey { get; set; } }").Count.ShouldBe(1);
        FindSerialised("public sealed class C { [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? ApiKey { get; set; } }").Count.ShouldBe(1);
        FindSerialised("""
            public sealed record Payload([field: JsonIgnore] string Token);
            public static class Use { public static Payload? Read(string s) => JsonSerializer.Deserialize<Payload>(s); }
            """).Count.ShouldBe(1);

        FindSerialised("public sealed class C { [JsonIgnore(Condition = JsonIgnoreCondition.Always)] public string? ApiKey { get; set; } }").ShouldBeEmpty();

        // [JsonInclude] makes a non-public member serialised.
        FindSerialised("public sealed class C { [JsonInclude] internal string? ApiKey { get; set; } }").Count.ShouldBe(1);
        FindPrinted("public sealed record R { [JsonInclude] internal string? ApiKey { get; set; } }").ShouldBeEmpty();

        // On a real field the field: target is the member itself; property: does not reach it.
        FindSerialised("public sealed class C { [JsonPropertyName(\"n\")] public string? Name { get; set; } [field: JsonIgnore] public string? ApiKey; }").ShouldBeEmpty();
        FindSerialised("public sealed class C { [JsonPropertyName(\"n\")] public string? Name { get; set; } [property: JsonIgnore] public string? ApiKey; }").Count.ShouldBe(1);
    }

    /// <summary>Non-vacuity for the baseline format: a regression and a stale ceiling are both reported.</summary>
    [Fact]
    public void ShrinkOnlyBaseline_ReportsRegressionsAndStaleCeilings()
    {
        var baseline = ShrinkOnlyBaseline.Parse("seed.baseline", ["# comment", "src/a.cs|2", "src/b.cs|1"], requireReason: false);
        var actual = new Dictionary<string, IReadOnlyList<RatchetSite>>(StringComparer.Ordinal)
        {
            ["src/a.cs"] = [new RatchetSite(1, "x")],
            ["src/c.cs"] = [new RatchetSite(4, "new")],
        };

        baseline.Regressions(actual).ShouldHaveSingleItem().ShouldStartWith("src/c.cs: 1 finding(s), seed.baseline allows 0.");
        baseline.StaleEntries(actual, path => path != "src/b.cs").ShouldBe(new[]
        {
            "src/a.cs: seed.baseline allows 2 but only 1 remain. Lower the entry to 1.",
            "src/b.cs: the file no longer exists. Remove the entry from seed.baseline.",
        });

        Should.Throw<ShouldAssertException>(() => ShrinkOnlyBaseline.Parse("seed.baseline", ["src/b.cs|1", "src/a.cs|1"], requireReason: false));
        Should.Throw<ShouldAssertException>(() => ShrinkOnlyBaseline.Parse("seed.baseline", ["src/a.cs|1"], requireReason: true));
        Should.Throw<ShouldAssertException>(() => ShrinkOnlyBaseline.Parse("seed.baseline", ["src/a.cs|0"], requireReason: false));
    }

    // Each source is a separate file, so partial declarations and usings can be split across files.
    private static IReadOnlyList<RatchetSite> FindPrinted(params string[] sources)
    {
        var index = new SourceTypeIndex(sources.Select(QualityRatchet.Parse).ToList());
        var custom = SecretPrintingDetector.RecordsWithCustomPrinting(index);
        var members = SecretPrintingDetector.ExistingMembers(index);
        return index.Roots.SelectMany(root => SecretPrintingDetector.FindPrintedSecrets(root, custom, members)).ToList();
    }

    private static IReadOnlyList<RatchetSite> FindSerialised(params string[] sources)
    {
        var index = new SourceTypeIndex(sources.Select(QualityRatchet.Parse).ToList());
        var members = SecretPrintingDetector.ExistingMembers(index);
        var serialised = SecretPrintingDetector.JsonSerialisedTypes(index, members);
        return index.Roots.SelectMany(root => SecretPrintingDetector.FindSerialisedSecrets(root, serialised, members)).ToList();
    }

    // Production assemblies only: test assemblies hold deliberate fixtures such as the ones below.
    private static IEnumerable<Type> LoadedBotNexusTypes()
    {
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "BotNexus.*.dll")
            .Where(path => !Path.GetFileName(path).Contains(".Tests", StringComparison.Ordinal)
                && !Path.GetFileName(path).Contains(".Scenarios.", StringComparison.Ordinal))
            .Select(path => Assembly.Load(AssemblyName.GetAssemblyName(path)));

        return assemblies.SelectMany(LoadableTypes);
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            return partial.Types.OfType<Type>();
        }
    }

    // A record that still uses the compiler-generated printer: both ToString and PrintMembers are
    // compiler-generated. A hand-written override of either drops the type out of the probe.
    private static bool UsesGeneratedPrinter(Type type)
    {
        const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        if (type.IsAbstract || type.ContainsGenericParameters)
            return false;

        var printMembers = type.GetMethod("PrintMembers", Declared, [typeof(StringBuilder)]);
        var toString = type.GetMethod(nameof(ToString), Declared, Type.EmptyTypes);
        return printMembers?.GetCustomAttribute<CompilerGeneratedAttribute>() is not null
            && toString?.GetCustomAttribute<CompilerGeneratedAttribute>() is not null;
    }

    // Inherited properties count: a derived record's generated PrintMembers calls the base's.
    private static IEnumerable<PropertyInfo> SecretStringProperties(Type type) =>
        UsesGeneratedPrinter(type)
            ? type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.PropertyType == typeof(string)
                    && property.GetIndexParameters().Length == 0
                    && SecretMemberName.IsSecret(property.Name))
            : [];

    // Builds an instance without running constructors, writes the sentinel to the property's
    // backing field and prints it. Types whose printer throws on the uninitialised state (a
    // computed property dereferencing null) are not provable at runtime and are skipped; the
    // source scan still covers them.
    private static bool TryPrintWithSentinel(Type type, PropertyInfo property, out string printed)
    {
        printed = string.Empty;
        var backingField = (property.DeclaringType ?? type).GetField($"<{property.Name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backingField is null)
            return false;

        var instance = RuntimeHelpers.GetUninitializedObject(type);
        backingField.SetValue(instance, Sentinel);
        try
        {
            printed = instance.ToString() ?? string.Empty;
            return true;
        }
        catch (NullReferenceException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // The runtime spelling of SourceTypeIndex.FullName: namespace, containing types and arity
    // ("N.Outer`1.Inner"), so the cross-check compares the same identity on both sides.
    private static string RuntimeQualifiedName(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        return (definition.FullName ?? definition.Name).Replace('+', '.');
    }

    private sealed record LeakyCredentialFixture(string User, string ApiKey);

    private record RedactedToStringBaseFixture(string ApiKey)
    {
        public override string ToString() => "redacted";
    }

    private sealed record DerivedFromRedactedToStringFixture(string User) : RedactedToStringBaseFixture("unset");

    private sealed record RedactedCredentialFixture(string User, string ApiKey)
    {
        private bool PrintMembers(StringBuilder builder)
        {
            builder.Append("User = ").Append(User);
            return true;
        }
    }
}
