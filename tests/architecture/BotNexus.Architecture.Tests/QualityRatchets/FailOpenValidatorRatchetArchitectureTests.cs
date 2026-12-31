namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Quality ratchet: a public or internal method or constructor must not accept a safety
/// dependency (<c>*Validator</c>, <c>*Policy</c>, <c>*Guard</c>, <c>IValidateOptions&lt;T&gt;</c>)
/// as an optional parameter defaulting to <c>null</c>. A caller that omits the argument gets no
/// validation at all, so the dependency fails open. Existing sites are frozen in
/// <c>FailOpenOptionalValidatorBaseline.baseline</c>, which may only shrink.
/// </summary>
/// <remarks>
/// Detection is syntactic over every <c>src/**/*.cs</c> file. Private members, members of private
/// nested types, lambdas and local functions are out of scope because they are not seams another
/// type can call without the dependency.
/// </remarks>
public sealed class FailOpenValidatorRatchetArchitectureTests : ArchitectureTest
{
    private const string BaselineFileName = "FailOpenOptionalValidatorBaseline.baseline";
    private const string Rule = "Safety dependencies (*Validator, *Policy, *Guard, IValidateOptions<T>) must be required parameters, not optional '= null'.";

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>>> Actual =
        new(() => QualityRatchet.ScanProduction(FailOpenOptionalValidatorDetector.Find));

    /// <summary>Upward direction: no file may gain an optional, null-defaulted safety dependency.</summary>
    [Fact]
    public void PublicAndInternalSignatures_AddNoOptionalSafetyDependencies() =>
        QualityRatchet.ShouldNotRegress(
            ShrinkOnlyBaseline.Load(BaselineFileName, requireReason: false),
            Actual.Value,
            Rule,
            "A caller that forgets the argument silently runs with no validation, so the check fails open instead of closed.",
            "Make the parameter required (drop '= null' and the '?'), register the dependency in DI, and pass it at every call site; tests pass a real or permissive instance explicitly.");

    /// <summary>Downward direction: a removed site must lower the baseline in the same change.</summary>
    [Fact]
    public void FailOpenOptionalValidatorBaseline_HasNoStaleEntries() =>
        QualityRatchet.ShouldHaveNoStaleEntries(
            ShrinkOnlyBaseline.Load(BaselineFileName, requireReason: false), Actual.Value, Repository, Rule);

    /// <summary>Non-vacuity: the detector flags each seeded fail-open shape.</summary>
    [Theory]
    [InlineData("public sealed class C { public C(IPathValidator? validator = null) { } }")]
    [InlineData("public sealed class C { internal void Run(ToolPolicy? policy = null) { } }")]
    [InlineData("public sealed class C(BodyGuard? guard = null) { }")]
    [InlineData("public sealed record R(string Name, LocalChildEnvironmentPolicy? Policy = default);")]
    [InlineData("public interface I { void Create(IPathValidator? validator = null); }")]
    [InlineData("public sealed class C { public C(IValidateOptions<GatewayOptions>? options = null) { } }")]
    [InlineData("public sealed class C { public C(Security.Validators.SchemaValidator? schema = default(Security.Validators.SchemaValidator)) { } }")]
    [InlineData("class C { public void Run(AccessPolicy policy = null) { } }")]
    [InlineData("using PathCheck = BotNexus.Security.IPathValidator; public sealed class C { public C(PathCheck? check = null) { } }")]
    [InlineData("namespace N { using Check = IPathValidator; public sealed class C { public void Run(Check? check = null) { } } }")]
    public void Detector_FlagsSeededFailOpenParameter(string source) =>
        FailOpenOptionalValidatorDetector.Find(QualityRatchet.Parse(source)).Count.ShouldBe(1, source);

    /// <summary>Non-vacuity: required dependencies, unrelated types and private seams are not flagged.</summary>
    [Theory]
    [InlineData("public sealed class C { public C(IPathValidator validator) { } }")]
    [InlineData("public sealed class C { public C(IPathValidator? validator) { } }")]
    [InlineData("public sealed class C { public C(ILogger? logger = null, string? name = null) { } }")]
    [InlineData("public sealed class C { private void Run(ToolPolicy? policy = null) { } }")]
    [InlineData("public sealed class C { void Run(ToolPolicy? policy = null) { } }")]
    [InlineData("public sealed class C { private sealed class N { public N(ToolPolicy? p = null) { } } }")]
    [InlineData("public sealed class C { public void Run() { void Local(ToolPolicy? p = null) { } Func<Guard?, int> f = (Guard? g) => 1; } }")]
    [InlineData("public sealed class C { public C(Policy? policy = null, Guard? guard = null) { } }")]
    [InlineData("public sealed class C { public C(ChannelStartRetryPolicy? retry = null, RunCompletionPolicy? completion = null) { } }")]
    [InlineData("public sealed record Report(int Hits, MemoryTemporalDecayPolicy? TemporalDecay = null);")]
    public void Detector_IgnoresRequiredUnrelatedAndPrivateParameters(string source) =>
        FailOpenOptionalValidatorDetector.Find(QualityRatchet.Parse(source)).ShouldBeEmpty(source);
}
