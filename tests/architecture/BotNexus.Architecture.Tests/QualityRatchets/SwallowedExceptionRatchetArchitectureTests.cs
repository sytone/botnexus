namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// Quality ratchet: production code must not swallow every exception without trace. A bare
/// <c>catch</c> or <c>catch (Exception)</c> without a <c>when</c> filter, whose body is empty or
/// only leaves with a default value, hides the failure from logs, callers and tests. Existing
/// sites are frozen in <c>SwallowedExceptionBaseline.baseline</c>, which may only shrink.
/// </summary>
/// <remarks>
/// See <see cref="SwallowedExceptionDetector"/> for the exact shapes. Catching a specific
/// exception type, filtering with <c>when</c>, logging, rethrowing or returning an explicit
/// failure result are all accepted, because each records a decision a reviewer can read.
/// </remarks>
public sealed class SwallowedExceptionRatchetArchitectureTests : ArchitectureTest
{
    private const string BaselineFileName = "SwallowedExceptionBaseline.baseline";
    private const string Rule = "No empty or silent catch-all: 'catch { }', 'catch (Exception) { }' and 'catch { return <default>; }' must not be added.";

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>>> Actual =
        new(() => QualityRatchet.ScanProduction(SwallowedExceptionDetector.Find));

    /// <summary>Upward direction: no file may gain a silent catch-all.</summary>
    [Fact]
    public void ProductionCode_AddsNoSilentCatchAll() =>
        QualityRatchet.ShouldNotRegress(
            ShrinkOnlyBaseline.Load(BaselineFileName, requireReason: false),
            Actual.Value,
            Rule,
            "A swallowed exception turns a real failure (including a security or validation failure) into a silent default that nobody can diagnose.",
            "Catch the specific exception you expect (or add a 'when' filter), and log it, rethrow it, or return an explicit failure result.");

    /// <summary>Downward direction: a fixed site must lower the baseline in the same change.</summary>
    [Fact]
    public void SwallowedExceptionBaseline_HasNoStaleEntries() =>
        QualityRatchet.ShouldHaveNoStaleEntries(
            ShrinkOnlyBaseline.Load(BaselineFileName, requireReason: false), Actual.Value, Repository, Rule);

    /// <summary>Non-vacuity: every seeded swallowing shape is flagged.</summary>
    [Theory]
    [InlineData("try { Run(); } catch { }")]
    [InlineData("try { Run(); } catch { /* best effort */ }")]
    [InlineData("try { Run(); } catch (Exception) { }")]
    [InlineData("try { Run(); } catch (System.Exception ex) { }")]
    [InlineData("try { return Run(); } catch { return null; }")]
    [InlineData("try { return Run(); } catch (Exception) { return default; }")]
    [InlineData("try { return Run(); } catch { return default(Result); }")]
    [InlineData("try { return Run(); } catch (Exception) { return new Result(); }")]
    [InlineData("try { return Run(); } catch { return new(); }")]
    [InlineData("try { return Run(); } catch { return []; }")]
    [InlineData("try { return Run(); } catch { return Array.Empty<string>(); }")]
    [InlineData("try { return Run(); } catch { return new string[0]; }")]
    [InlineData("try { return Run(); } catch { return string.Empty; }")]
    [InlineData("try { return Run(); } catch { return \"\"; }")]
    [InlineData("try { Run(); } catch { return; }")]
    [InlineData("foreach (var x in xs) { try { Run(x); } catch { continue; } }")]
    [InlineData("try { return Run(); } catch { return null!; }")]
    [InlineData("try { return Run(); } catch { return default!; }")]
    [InlineData("try { return Run(); } catch (Exception) { return (null); }")]
    [InlineData("try { return Run(); } catch { return (new Result())!; }")]
    public void Detector_FlagsSeededSilentCatchAll(string body) =>
        SwallowedExceptionDetector.Find(Wrap(body)).Count.ShouldBe(1, body);

    /// <summary>Non-vacuity: narrowed, filtered, logged, rethrown or failure-returning catches are accepted.</summary>
    [Theory]
    [InlineData("try { Run(); } catch (IOException) { }")]
    [InlineData("try { Run(); } catch (Exception ex) when (ex is IOException) { }")]
    [InlineData("try { Run(); } catch (Exception ex) { logger.LogWarning(ex, \"failed\"); }")]
    [InlineData("try { Run(); } catch { throw; }")]
    [InlineData("try { return Run(); } catch (Exception ex) { return Result.Failure(ex.Message); }")]
    [InlineData("try { return Run(); } catch (Exception ex) { return new Result(ex.Message); }")]
    [InlineData("try { return Run(); } catch { return false; }")]
    [InlineData("try { Run(); } catch (Exception ex) { Log(ex); return; }")]
    public void Detector_IgnoresHandledCatches(string body) =>
        SwallowedExceptionDetector.Find(Wrap(body)).ShouldBeEmpty(body);

    /// <summary>A using alias for Exception is still a catch-all; an alias for a narrow type is not.</summary>
    [Fact]
    public void Detector_ExpandsUsingAliasesForTheCaughtType()
    {
        SwallowedExceptionDetector.Find(QualityRatchet.Parse(
            "using AnyError = System.Exception; class C { void M() { try { Run(); } catch (AnyError) { } } }")).Count.ShouldBe(1);
        SwallowedExceptionDetector.Find(QualityRatchet.Parse(
            "using IoError = System.IO.IOException; class C { void M() { try { Run(); } catch (IoError) { } } }")).ShouldBeEmpty();
    }

    private static Microsoft.CodeAnalysis.SyntaxNode Wrap(string body) =>
        QualityRatchet.Parse($"class C {{ object M() {{ {body} return null; }} }}");
}
