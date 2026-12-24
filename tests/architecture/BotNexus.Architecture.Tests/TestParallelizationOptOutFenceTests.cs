using System.Text.RegularExpressions;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// Keeps every test assembly parallel by default. Opting out — assembly-wide
/// <c>DisableTestParallelization</c>, a <c>DisableParallelization</c> collection, or a serial
/// <c>xunit.runner.json</c> — is allowed only for process-wide state that has no isolating
/// alternative (environment variables, statics, process counters, live-API rate limits), and
/// each one must be listed with that reason in <c>TestParallelizationOptOuts.baseline</c>.
/// </summary>
/// <remarks>
/// The allowlist is shrink-only in practice: a new opt-out fails until it is justified, and an
/// entry whose opt-out was removed fails until the entry is deleted, so the list never outlives
/// the code it excuses.
/// </remarks>
public sealed class TestParallelizationOptOutFenceTests : ArchitectureTest
{
    private const string BaselineFileName = "TestParallelizationOptOuts.baseline";

    private static readonly Regex AttributeOptOut = new(
        @"\[\s*(?:assembly\s*:\s*)?Collection(?:Behavior|Definition)(?:Attribute)?\s*\(.*" +
        @"\b(?:(?:DisableTestParallelization|DisableParallelization)\s*=\s*true|MaxParallelThreads\s*=\s*1\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RunnerJsonOptOut = new(
        @"""(?:parallelizeTestCollections""\s*:\s*false|maxParallelThreads""\s*:\s*1\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Pins what counts as an opt-out so prose and string literals never do.</summary>
    [Theory]
    [InlineData("[assembly: CollectionBehavior(DisableTestParallelization = true)]", true)]
    [InlineData("[CollectionDefinition(Name, DisableParallelization = true)]", true)]
    [InlineData("[assembly: CollectionBehavior(MaxParallelThreads = 1)]", true)]
    [InlineData("[CollectionDefinition(Name)]", false)]
    [InlineData("[CollectionDefinition(Name, DisableParallelization = false)]", false)]
    [InlineData("/// with <c>DisableParallelization = true</c> so xUnit", false)]
    [InlineData("$\"must set DisableParallelization = true, otherwise \"", false)]
    public void AttributeClassifier_MatchesOnlyDeclarations(string line, bool expected) =>
        IsAttributeOptOut(line).ShouldBe(expected);

    /// <summary>Every opt-out must be on the reviewed allowlist with its reason.</summary>
    [Fact]
    public void Tests_DoNotOptOutOfParallelizationWithoutAListedReason()
    {
        var allowed = ReadBaseline();
        var unlisted = ScanOptOuts()
            .Where(pair => pair.Value > (allowed.TryGetValue(pair.Key, out var entry) ? entry.Count : 0))
            .Select(pair => $"{pair.Key}: {pair.Value} opt-out(s)")
            .ToList();

        unlisted.ShouldBeEmpty(
            "Tests run in parallel. Isolate the state instead (own temp dir, in-memory store, injected " +
            "clock/console/environment, per-test instance). Only process-wide state with no isolating " +
            $"alternative may opt out, listed with its reason in {BaselineFileName}:" +
            Environment.NewLine + string.Join(Environment.NewLine, unlisted));
    }

    /// <summary>Allowlist entries must carry a reason and must still match a real opt-out.</summary>
    [Fact]
    public void Allowlist_HasReasonsAndNoStaleEntries()
    {
        var actual = ScanOptOuts();
        var problems = new List<string>();
        foreach (var (path, entry) in ReadBaseline())
        {
            if (string.IsNullOrWhiteSpace(entry.Reason))
                problems.Add($"{path}: missing reason");
            var count = actual.GetValueOrDefault(path);
            if (count < entry.Count)
                problems.Add($"{path}: allows {entry.Count} but {count} remain; lower or remove the entry");
        }

        problems.ShouldBeEmpty(string.Join(Environment.NewLine, problems));
    }

    private static bool IsAttributeOptOut(string line) =>
        !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && AttributeOptOut.IsMatch(line);

    private Dictionary<string, int> ScanOptOuts()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Repository.TestsRoot, "*.*", SearchOption.AllDirectories))
        {
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith($"{sep}{nameof(TestParallelizationOptOutFenceTests)}.cs", StringComparison.Ordinal))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            var count = name.EndsWith(".cs", StringComparison.Ordinal)
                ? File.ReadLines(file).Count(IsAttributeOptOut)
                : name.Equals("xunit.runner.json", StringComparison.OrdinalIgnoreCase)
                    && RunnerJsonOptOut.IsMatch(File.ReadAllText(file)) ? 1 : 0;

            if (count > 0)
                result[Path.GetRelativePath(Repository.Root, file).Replace(sep, '/')] = count;
        }

        return result;
    }

    private static Dictionary<string, (int Count, string Reason)> ReadBaseline() =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, BaselineFileName))
            .Where(line => !string.IsNullOrWhiteSpace(line) && !line.StartsWith('#'))
            .Select(line => line.Split('|', 3))
            .ToDictionary(
                parts => parts[0],
                parts => (int.Parse(parts[1]), parts.Length > 2 ? parts[2].Trim() : string.Empty),
                StringComparer.Ordinal);
}
