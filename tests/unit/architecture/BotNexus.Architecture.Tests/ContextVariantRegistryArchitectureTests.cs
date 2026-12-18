using System.Text.RegularExpressions;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// Fitness fence for the startup-frozen context-variant registry (#2433).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a source-level fence.</b> #2433 states plainly that reflection must happen ONCE at
/// startup and never on the prompt-build path, because prompt assembly runs on every turn of every
/// agent. The behaviour suite proves the CURRENT code obeys that with a scan counter; it cannot
/// prevent the next author from reaching for <c>GetCustomAttributes</c> inside a section builder,
/// where the counter would move but no existing assertion would notice until someone profiled a
/// slow gateway.
/// </para>
/// <para>
/// <b>And a fence against the shape that was removed.</b> The defect #2433 fixes was a
/// <c>switch</c> over <c>ModelFamilyDetector</c> constants with <c>_ =&gt; []</c> as the fallback:
/// an unrecognised family silently received zero guidance. Re-introducing a family switch inside a
/// prompt section would restore that fail-open one family at a time, so it fails here instead.
/// </para>
/// </remarks>
public class ContextVariantRegistryArchitectureTests : ArchitectureTest
{
    /// <summary>The one file permitted to reflect over prompt-variant declarations.</summary>
    private const string SanctionedRegistry =
        "src/gateway/BotNexus.Gateway.Context/Variants/ContextVariantRegistry.cs";

    private const string SanctionedSectionRegistry =
        "src/gateway/BotNexus.Gateway.Context/ContextSectionRegistry.cs";

    /// <summary>Discovery APIs that must not appear outside the startup-frozen registries.</summary>
    private static readonly Regex ReflectionUse = new(
        @"\b(GetCustomAttributes?|GetTypes|GetMethods|GetProperties|GetConstructors?|Activator\s*\.\s*CreateInstance|Assembly\s*\.\s*Load)\b",
        RegexOptions.Compiled);

    /// <summary>
    /// A family switch: a <c>switch</c> whose arms name <see cref="ModelFamilyDetector"/> constants.
    /// This is the exact shape #2433 deleted.
    /// </summary>
    private static readonly Regex FamilySwitch = new(
        @"ModelFamilyDetector\s*\.\s*(Claude|Gpt|Gemini|Copilot|DeepSeek|Qwen|Llama)\s*=>",
        RegexOptions.Compiled);


    /// <summary>
    /// AC3: no reflection on the context-build path. Only the two startup-frozen registries discover
    /// compiled sections and instruction variants.
    /// </summary>
    [Fact]
    public void OnlyFrozenRegistries_ReflectInsideTheContextAssembly()
    {
        var offenders = new List<string>();

        foreach (var file in EnumeratePromptSources())
        {
            var relative = ToRepoRelative(file);
            if (string.Equals(relative, SanctionedRegistry, StringComparison.OrdinalIgnoreCase)
                || string.Equals(relative, SanctionedSectionRegistry, StringComparison.OrdinalIgnoreCase))
                continue;

            if (ReflectionUse.IsMatch(StripComments(File.ReadAllText(file))))
                offenders.Add(relative);
        }

        offenders.ShouldBeEmpty(
            "#2433 requires discovery to happen ONCE at startup, inside " +
            $"{SanctionedRegistry} or {SanctionedSectionRegistry}, and never on the context-build path -- context assembly runs on " +
            "every turn of every agent, so a type scan there is a per-turn cost paid forever. " +
            "Declare the variant with [ContextVariant] and let the frozen registry resolve it. " +
            "Offenders: " + string.Join("; ", offenders));
    }

    [Fact]
    public void FrozenRegistries_DoNotLoadExternalAssemblies()
    {
        foreach (var registry in new[] { SanctionedRegistry, SanctionedSectionRegistry })
        {
            Regex.IsMatch(StripComments(File.ReadAllText(ResolvePath(registry))),
                @"\bAssembly\s*\.\s*Load\w*\b").ShouldBeFalse(
                $"{registry} must inspect supplied compiled types, not load arbitrary external assemblies.");
        }
    }

    /// <summary>
    /// AC1/AC2: the hardcoded family switch is gone and does not come back. A switch arm per family
    /// is how the fail-open was spelled: every family the switch had not heard of got nothing.
    /// </summary>
    [Fact]
    public void NoPromptSection_SwitchesOnModelFamily()
    {
        var offenders = EnumeratePromptSources()
            .Where(file => FamilySwitch.IsMatch(StripComments(File.ReadAllText(file))))
            .Select(ToRepoRelative)
            .ToList();

        offenders.ShouldBeEmpty(
            "Per-family prompt content is DECLARED with [ContextVariant(sectionId, Family = ...)] " +
            "and resolved through the frozen ladder (#2433). A switch over ModelFamilyDetector " +
            "constants is the shape that was removed: it emitted nothing at all for any family it " +
            "had never heard of. Offenders: " + string.Join("; ", offenders));
    }

    /// <summary>
    /// The registry must consume <c>ModelFamilyVersion</c> rather than growing a second version
    /// parser -- the standing constraint from #2374, restated as an explicit clause of #2433.
    /// </summary>
    [Fact]
    public void VariantRegistry_ParsesVersionsThroughModelFamilyVersion()
    {
        var source = File.ReadAllText(ResolvePath(SanctionedRegistry));

        source.Contains("ModelFamilyVersion.TryParse", StringComparison.Ordinal).ShouldBeTrue(
            "#2433 requires version matching to reuse ModelFamilyVersion (#2374). A second parser " +
            "is how 'claude-opus-4.50' sorted below 'claude-opus-4.6' the first time.");
    }

    /// <summary>
    /// Vacuity guard: a fence that enumerated nothing would pass for the wrong reason, and the
    /// sanctioned file must actually exist or the exemption above is silently exempting nothing.
    /// </summary>
    [Fact]
    public void Fence_IsNotVacuous()
    {
        EnumeratePromptSources().Count.ShouldBeGreaterThan(10,
            "expected to enumerate the prompts assembly's sources; enumeration is broken");

        File.Exists(ResolvePath(SanctionedRegistry)).ShouldBeTrue(
            $"{SanctionedRegistry} must exist; if the registry moved, update this fence deliberately.");
        File.Exists(ResolvePath(SanctionedSectionRegistry)).ShouldBeTrue(
            $"{SanctionedSectionRegistry} must exist; built-in discovery must remain behind its frozen registry.");

        // The detectors must fire on the shapes they claim to detect.
        ReflectionUse.IsMatch("member.GetCustomAttributes<ContextVariantAttribute>()").ShouldBeTrue();
        ReflectionUse.IsMatch("type.GetConstructor(Type.EmptyTypes)").ShouldBeTrue();
        ReflectionUse.IsMatch("Activator.CreateInstance(type)").ShouldBeTrue();
        FamilySwitch.IsMatch("ModelFamilyDetector.Claude => ClaudeGuidance,").ShouldBeTrue();
        FamilySwitch.IsMatch("var family = ModelFamilyDetector.Claude;").ShouldBeFalse();
    }

    // ---- helpers ----

    private List<string> EnumeratePromptSources() =>
        Directory
            .EnumerateFiles(
                Path.Combine(Repository.Root, "src", "gateway", "BotNexus.Gateway.Context"),
                "*.cs",
                SearchOption.AllDirectories)
            .Where(static path =>
            {
                var normalized = path.Replace('\\', '/');
                return !normalized.Contains("/bin/") && !normalized.Contains("/obj/");
            })
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Strips comments so a doc comment that DESCRIBES the removed switch (as several deliberately
    /// do, to explain why it went) is not mistaken for the switch itself.
    /// </summary>
    private static string StripComments(string source)
    {
        source = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(source, @"^\s*//.*$", string.Empty, RegexOptions.Multiline);
    }

    private string ResolvePath(string relative) =>
        Path.Combine(Repository.Root, relative.Replace('/', Path.DirectorySeparatorChar));

    private string ToRepoRelative(string absolute) =>
        Path.GetRelativePath(Repository.Root, absolute).Replace('\\', '/');

}
