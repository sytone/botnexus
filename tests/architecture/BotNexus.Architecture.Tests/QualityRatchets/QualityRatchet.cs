using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BotNexus.Architecture.Tests.QualityRatchets;

/// <summary>
/// One offending declaration or statement found by a quality ratchet, located by line so the
/// failure message points straight at the code to change.
/// </summary>
internal sealed record RatchetSite(int Line, string Detail);

/// <summary>
/// A production C# file parsed once and shared by every quality ratchet, so the rules do not
/// each pay for a whole-tree parse.
/// </summary>
internal sealed record ProductionSourceFile(string RelativePath, SyntaxNode Root);

/// <summary>
/// Shared plumbing for the review-defect quality ratchets (secret printing, fail-open optional
/// validators, swallowed exceptions): the parsed production source set, the shrink-only baseline
/// format and the failure-message shape every rule uses.
/// </summary>
internal static class QualityRatchet
{
    /// <summary>
    /// The AGENTS.md section that states the rules these ratchets enforce. Every failure message
    /// links it so an author can read the rule without opening the test.
    /// </summary>
    public const string RulesLink =
        "AGENTS.md § Correctness and Security Rules (https://github.com/sytone/botnexus/blob/main/AGENTS.md#correctness-and-security-rules)";

    private static readonly Lazy<IReadOnlyList<ProductionSourceFile>> Sources = new(LoadProductionSources);

    /// <summary>
    /// Every <c>*.cs</c> file under <c>src/</c>, excluding build output. Razor files are out of
    /// scope because their C# is not parseable without the Razor generator.
    /// </summary>
    public static IReadOnlyList<ProductionSourceFile> ProductionSources => Sources.Value;

    /// <summary>Parses a snippet the same way production files are parsed, for detector self-tests.</summary>
    public static SyntaxNode Parse(string source) =>
        CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)).GetRoot();

    /// <summary>The one-based line on which <paramref name="node"/> starts.</summary>
    public static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary>Runs <paramref name="detector"/> over every production file and keeps files with findings.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>> ScanProduction(
        Func<SyntaxNode, IReadOnlyList<RatchetSite>> detector)
    {
        var results = new Dictionary<string, IReadOnlyList<RatchetSite>>(StringComparer.Ordinal);
        foreach (var file in ProductionSources)
        {
            var sites = detector(file.Root);
            if (sites.Count > 0)
                results[file.RelativePath] = sites;
        }

        return results;
    }

    /// <summary>
    /// Builds the failure text every ratchet uses: what rule broke, why it matters, how to fix it,
    /// and where the rule is written down.
    /// </summary>
    public static string Message(string rule, string why, string how, IEnumerable<string> violations) =>
        $"RULE: {rule}{Environment.NewLine}" +
        $"WHY: {why}{Environment.NewLine}" +
        $"HOW TO FIX: {how}{Environment.NewLine}" +
        $"SEE: {RulesLink}{Environment.NewLine}" +
        "Violations:" + Environment.NewLine + string.Join(Environment.NewLine, violations);

    /// <summary>
    /// Upward ratchet direction: fails, naming the rule, its reason and its fix, when any file
    /// has more findings than <paramref name="baseline"/> allows.
    /// </summary>
    public static void ShouldNotRegress(
        ShrinkOnlyBaseline baseline,
        IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>> actual,
        string rule,
        string why,
        string how)
    {
        var regressions = baseline.Regressions(actual);
        regressions.ShouldBeEmpty(Message(
            rule,
            why,
            how + $" Do not add or raise entries in {baseline.FileName}; it is shrink-only.",
            regressions));
    }

    /// <summary>
    /// Downward ratchet direction: fails when an entry in <paramref name="baseline"/> is above the
    /// actual count, so a fix lowers the ceiling in the same change.
    /// </summary>
    public static void ShouldHaveNoStaleEntries(
        ShrinkOnlyBaseline baseline,
        IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>> actual,
        RepositoryLayout repository,
        string rule)
    {
        var stale = baseline.StaleEntries(actual, path => File.Exists(repository.Path(path.Split('/'))));
        stale.ShouldBeEmpty(Message(
            rule,
            $"{baseline.FileName} is shrink-only; headroom left by a fix would let a different violation in unnoticed.",
            "Lower or remove the listed entries in the same change that removed the violations.",
            stale));
    }

    private static IReadOnlyList<ProductionSourceFile> LoadProductionSources()
    {
        var repository = new RepositoryLayout(AppContext.BaseDirectory);
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        var files = EnumerateSourceFiles(repository.SourceRoot)
            .AsParallel()
            .Select(absolute => new ProductionSourceFile(
                Path.GetRelativePath(repository.Root, absolute).Replace(Path.DirectorySeparatorChar, '/'),
                CSharpSyntaxTree.ParseText(File.ReadAllText(absolute), options, absolute).GetRoot()))
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .ToArray();

        files.Length.ShouldBeGreaterThan(0, $"no production C# found under {repository.SourceRoot}; every quality ratchet would pass vacuously.");
        return files;
    }

    // Prune build output and dot-directories during descent rather than enumerating them and
    // filtering afterwards: obj/ trees hold generated files that are never scanned.
    private static IEnumerable<string> EnumerateSourceFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
                yield return file;

            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(child);
                if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.'))
                    continue;
                pending.Push(child);
            }
        }
    }
}

/// <summary>
/// A per-file exact-count ceiling that may only shrink. A file above its count, or a new file
/// with any finding, is a regression; a file below its count, or an entry whose file is gone,
/// is stale and must be lowered in the change that fixed it, so freed headroom cannot be spent
/// on a different violation later.
/// </summary>
/// <remarks>
/// Format: <c>relative/path.cs|count</c>, or <c>relative/path.cs|count|reason</c> when the
/// baseline requires a reason. Lines starting with <c>#</c> are comments. Entries are sorted
/// ordinally and unique.
/// </remarks>
internal sealed class ShrinkOnlyBaseline
{
    private ShrinkOnlyBaseline(string fileName, IReadOnlyList<BaselineEntry> entries)
    {
        FileName = fileName;
        Entries = entries;
        Counts = entries.ToDictionary(entry => entry.Path, entry => entry.Count, StringComparer.Ordinal);
    }

    /// <summary>The baseline file name, copied to the test output directory.</summary>
    public string FileName { get; }

    /// <summary>Entries in file order.</summary>
    public IReadOnlyList<BaselineEntry> Entries { get; }

    /// <summary>Frozen count per repository-relative path.</summary>
    public IReadOnlyDictionary<string, int> Counts { get; }

    /// <summary>
    /// Loads <paramref name="fileName"/> from the test output directory. When
    /// <paramref name="requireReason"/> is set, every entry must carry a non-empty third field.
    /// </summary>
    public static ShrinkOnlyBaseline Load(string fileName, bool requireReason)
    {
        var path = Path.Combine(AppContext.BaseDirectory, fileName);
        File.Exists(path).ShouldBeTrue($"The baseline '{fileName}' must be copied to the test output directory.");
        return Parse(fileName, File.ReadAllLines(path, Encoding.UTF8), requireReason);
    }

    /// <summary>
    /// Parses baseline text and enforces the format (positive counts, sorted unique paths, a
    /// reason where required); exposed so the format rules can be tested on seeded text.
    /// </summary>
    public static ShrinkOnlyBaseline Parse(string fileName, IEnumerable<string> lines, bool requireReason)
    {
        var entries = new List<BaselineEntry>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var parts = line.Split('|', 3);
            parts.Length.ShouldBeGreaterThanOrEqualTo(2, $"{fileName}: malformed line '{raw}'. Expected 'relative/path.cs|count'.");
            int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                .ShouldBeTrue($"{fileName}: the count in '{raw}' must be a non-negative integer.");
            count.ShouldBeGreaterThan(0, $"{fileName}: '{raw}' has a zero count. Remove the entry instead.");

            var reason = parts.Length == 3 ? parts[2].Trim() : string.Empty;
            if (requireReason)
                reason.ShouldNotBeNullOrWhiteSpace($"{fileName}: '{raw}' must state why the file is allowed ('path|count|reason').");

            entries.Add(new BaselineEntry(parts[0].Trim(), count, reason));
        }

        var paths = entries.Select(entry => entry.Path).ToArray();
        paths.ShouldBe(paths.OrderBy(path => path, StringComparer.Ordinal).ToArray(), $"{fileName}: entries must be sorted by path.");
        paths.Distinct(StringComparer.Ordinal).Count().ShouldBe(paths.Length, $"{fileName}: entry paths must be unique.");
        return new ShrinkOnlyBaseline(fileName, entries);
    }

    /// <summary>Files whose finding count is above the frozen ceiling, with the offending sites.</summary>
    public IReadOnlyList<string> Regressions(IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>> actual) =>
        actual
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Where(pair => pair.Value.Count > Counts.GetValueOrDefault(pair.Key))
            .Select(pair =>
                $"{pair.Key}: {pair.Value.Count} finding(s), {FileName} allows {Counts.GetValueOrDefault(pair.Key)}. " +
                string.Join("; ", pair.Value.Select(site => $"L{site.Line} {site.Detail}")))
            .ToArray();

    /// <summary>
    /// Entries whose frozen count is above the actual count, or whose file no longer exists
    /// according to <paramref name="fileExists"/>.
    /// </summary>
    public IReadOnlyList<string> StaleEntries(
        IReadOnlyDictionary<string, IReadOnlyList<RatchetSite>> actual,
        Func<string, bool> fileExists)
    {
        var stale = new List<string>();
        foreach (var entry in Entries)
        {
            if (!fileExists(entry.Path))
            {
                stale.Add($"{entry.Path}: the file no longer exists. Remove the entry from {FileName}.");
                continue;
            }

            var count = actual.TryGetValue(entry.Path, out var sites) ? sites.Count : 0;
            if (count < entry.Count)
            {
                stale.Add(count == 0
                    ? $"{entry.Path}: no findings remain. Remove the entry from {FileName}."
                    : $"{entry.Path}: {FileName} allows {entry.Count} but only {count} remain. Lower the entry to {count}.");
            }
        }

        return stale;
    }
}

/// <summary>One frozen ceiling: a repository-relative path, its exact count and, where required, why it is allowed.</summary>
internal sealed record BaselineEntry(string Path, int Count, string Reason);
