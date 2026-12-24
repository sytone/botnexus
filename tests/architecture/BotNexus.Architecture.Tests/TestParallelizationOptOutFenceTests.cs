using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// Keeps every test assembly parallel by default. Opting out — assembly-wide
/// <c>DisableTestParallelization</c> or <c>CollectionPerAssembly</c>, a <c>DisableParallelization</c>
/// collection, <c>MaxParallelThreads = 1</c>, or a serial <c>xunit.runner.json</c> — is allowed only
/// for process-wide state that has no isolating alternative (environment variables, statics, process
/// counters, live-API rate limits), and each one must be listed with that reason in
/// <c>TestParallelizationOptOuts.baseline</c>.
/// </summary>
/// <remarks>
/// Attributes are read from the syntax tree, so multiline, qualified and <c>...Attribute</c>-suffixed
/// forms count while comments and string literals never do. The allowlist is shrink-only in practice:
/// a new opt-out fails until it is justified, and an entry whose opt-out was removed fails until the
/// entry is deleted.
/// </remarks>
public sealed class TestParallelizationOptOutFenceTests : ArchitectureTest
{
    private const string BaselineFileName = "TestParallelizationOptOuts.baseline";

    /// <summary>Pins what counts as an opt-out so prose and string literals never do.</summary>
    [Theory]
    [InlineData("[assembly: CollectionBehavior(DisableTestParallelization = true)]", 1)]
    [InlineData("[assembly: Xunit.CollectionBehaviorAttribute(\n    DisableTestParallelization = true)]", 1)]
    [InlineData("[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]", 1)]
    [InlineData("[assembly: CollectionBehavior(MaxParallelThreads = 1)]", 1)]
    [InlineData("[CollectionDefinition(Name,\n    DisableParallelization = true)] class C { }", 1)]
    [InlineData("[CollectionDefinition(Name)] class C { }", 0)]
    [InlineData("[CollectionDefinition(Name, DisableParallelization = false)] class C { }", 0)]
    [InlineData("[assembly: CollectionBehavior(CollectionBehavior.CollectionPerClass)]", 0)]
    [InlineData("/// with <c>[CollectionDefinition(N, DisableParallelization = true)]</c>\nclass C { }", 0)]
    [InlineData("class C { string s = \"[CollectionDefinition(N, DisableParallelization = true)]\"; }", 0)]
    public void SourceClassifier_CountsOnlyAttributeDeclarations(string source, int expected) =>
        CountSourceOptOuts(source).ShouldBe(expected);

    /// <summary>Pins which runner settings serialise collections.</summary>
    [Theory]
    [InlineData("""{ "parallelizeTestCollections": false }""", 1)]
    [InlineData("""{ "maxParallelThreads": 1 }""", 1)]
    [InlineData("""{ "parallelizeAssembly": false, "maxParallelThreads": 4 }""", 0)]
    public void RunnerJsonClassifier_CountsSerialSettings(string json, int expected) =>
        CountRunnerJsonOptOuts(json).ShouldBe(expected);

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

    // Counts attributes by syntax: the rightmost name (with or without the Attribute suffix) is
    // CollectionBehavior or CollectionDefinition, and an argument serialises execution.
    private static int CountSourceOptOuts(string source) =>
        CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes()
            .OfType<AttributeSyntax>()
            .Count(attribute =>
                AttributeName(attribute) is "CollectionBehavior" or "CollectionDefinition"
                && attribute.ArgumentList?.Arguments.Any(SerialisesExecution) == true);

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = attribute.Name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            _ => attribute.Name.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static bool SerialisesExecution(AttributeArgumentSyntax argument)
    {
        var value = argument.Expression.ToString().Trim();
        return argument.NameEquals?.Name.Identifier.ValueText switch
        {
            "DisableTestParallelization" or "DisableParallelization" => value == "true",
            "MaxParallelThreads" => value == "1",
            null => value.EndsWith("CollectionPerAssembly", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static int CountRunnerJsonOptOuts(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var root = document.RootElement;
        var serialCollections = root.TryGetProperty("parallelizeTestCollections", out var parallel)
            && parallel.ValueKind == JsonValueKind.False;
        var singleThread = root.TryGetProperty("maxParallelThreads", out var threads)
            && threads.ValueKind == JsonValueKind.Number && threads.GetInt32() == 1;
        return serialCollections || singleThread ? 1 : 0;
    }

    private Dictionary<string, int> ScanOptOuts()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Repository.TestsRoot, "*.*", SearchOption.AllDirectories))
        {
            var sep = Path.DirectorySeparatorChar;
            if (file.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase)
                || file.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            var count = name.EndsWith(".cs", StringComparison.Ordinal)
                ? File.ReadAllText(file) is var source && source.Contains("Collection", StringComparison.Ordinal)
                    ? CountSourceOptOuts(source) : 0
                : name.Equals("xunit.runner.json", StringComparison.OrdinalIgnoreCase)
                    ? CountRunnerJsonOptOuts(File.ReadAllText(file)) : 0;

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
