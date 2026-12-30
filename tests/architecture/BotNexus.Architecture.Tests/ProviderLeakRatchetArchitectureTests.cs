using System.Text;
using System.Text.RegularExpressions;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// Epic #5291 — provider-specific code lives only in its provider package. Core, gateway, API, CLI,
/// Portal and extensions work through provider contracts discovered from DI
/// (<see cref="IModelCatalogContributor"/>, <c>IProviderServiceContributor</c>), so adding a provider
/// changes no file outside its package. This ratchet freezes the references to concrete providers
/// that still exist outside those packages and only lets the count go down.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> Every <c>*.cs</c> and <c>*.razor</c> file under <c>src/</c>, except the provider
/// packages themselves (<c>src/agent/BotNexus.Agent.Providers.&lt;Name&gt;/</c> for every name other
/// than <c>Core</c> and its <c>Core.*</c> contract packages) and build output. That covers
/// <c>src/gateway/**</c> (gateway, API, CLI), <c>src/extensions/**</c> (including the Portal),
/// <c>src/domain/**</c>, Providers.Core, Providers.Core.Cli and Agent.Core.
/// </para>
/// <para>
/// <b>Host project references.</b> Hosts discover contributors by loading the provider assemblies
/// they ship with, so a ProjectReference to a concrete provider package from a non-test project
/// under <c>src/</c> is also a per-provider edit outside the package. Each such
/// <c>&lt;ProjectReference&gt;</c> counts once against the project file's baseline entry; XML
/// comments are ignored and test projects are out of scope. A wildcard reference such as
/// <c>BotNexus.Agent.Providers.*.Cli\*.csproj</c> names no provider, so it is the neutral way for a
/// host to ship every provider package of one kind and is not counted.
/// </para>
/// <para>
/// <b>What counts as a reference.</b> Outside comments, any case-insensitive occurrence of a concrete
/// provider name (<c>Copilot</c>, <c>Anthropic</c>, <c>OpenAI</c>, <c>Foundry</c>, <c>Ollama</c>,
/// <c>GitHubModels</c>/<c>github-models</c>, <c>Gemini</c>, <c>IntegrationMock</c>) or of a vendor
/// host that does not contain one (<c>models.inference.ai.azure.com</c>,
/// <c>generativelanguage.googleapis.com</c>), plus any namespace or type qualified by a concrete
/// provider package (<c>BotNexus.Agent.Providers.&lt;Name&gt;</c> other than <c>Core</c>), so a
/// provider absent from the vendor list is still caught. A qualified name counts once. That catches type and namespace references to the
/// provider assemblies, provider keys, vendor hosts and provider-specific UI text alike. Comments
/// are ignored because prose naming a provider does not couple code to it.
/// </para>
/// <para>
/// <b>Wire-protocol API kinds are neutral.</b> The quoted API kinds <c>"openai-completions"</c>,
/// <c>"openai-responses"</c>, <c>"openai-compat"</c> and <c>"anthropic-messages"</c> name wire
/// protocols that many providers speak (Ollama, Foundry and any OpenAI-compatible server use
/// <c>openai-completions</c>), so they are not provider references and are not counted. Provider-
/// owned API kinds such as <c>"github-copilot-responses"</c> name one provider and are counted.
/// </para>
/// <para>
/// <b>The baseline is shrink-only.</b> A file above its frozen count, or a new file with any
/// reference, fails and points at #5291. A file below its count, or a baseline entry whose file
/// is gone or clean, also fails so a removal is recorded in the same change that made it.
/// </para>
/// </remarks>
public sealed class ProviderLeakRatchetArchitectureTests : ArchitectureTest
{
    private const string BaselineFileName = "ProviderLeakBaseline.baseline";

    private static readonly Regex ProviderReference = new(
        @"BotNexus\.Agent\.Providers\.(?!Core\b)[A-Za-z_]\w*" +
        @"|copilot|anthropic|openai|foundry|ollama|github-?models|gemini|integration-?mock" +
        @"|models\.inference\.ai\.azure\.com|generativelanguage\.googleapis\.com",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex ProviderProjectReference = new(
        @"<ProjectReference\b[^>]*\bInclude\s*=\s*""[^""]*BotNexus\.Agent\.Providers\.(?!Core(?:\.\w+)*\.csproj)[A-Za-z_][\w.]*\.csproj""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex XmlComment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex NeutralWireApiKind = new(
        @"""(?:openai-completions|openai-responses|openai-compat|anthropic-messages)""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string ProviderPackagePrefix = "src/agent/BotNexus.Agent.Providers.";
    private const string ProviderCorePackage = "Core";

    /// <summary>
    /// Upward direction: no file outside the provider packages may name more concrete providers than
    /// its frozen count, and a file absent from the baseline may name none.
    /// </summary>
    [Fact]
    public void CodeOutsideProviderPackages_AddsNoProviderReferences()
    {
        var baseline = ReadBaseline();
        var offenders = new List<string>();

        foreach (var (path, sites) in Scan().OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var allowed = baseline.TryGetValue(path, out var count) ? count : 0;
            if (sites.Count > allowed)
            {
                offenders.Add(
                    $"{path}: {sites.Count} provider reference(s), baseline allows {allowed}. " +
                    string.Join("; ", sites.Take(5).Select(site => $"L{site.Line} '{site.Token}'")));
            }
        }

        offenders.ShouldBeEmpty(
            "Provider-specific code lives only in its provider package (epic #5291). Core, gateway, API, " +
            "CLI and Portal must reach providers through contracts discovered from DI (IModelCatalogContributor, " +
            "IProviderServiceContributor, ...) so adding a provider changes no file outside its package. " +
            "Move the provider-specific logic into the provider package behind a contract instead of adding " +
            "to the baseline. Violations:" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>
    /// Downward direction: a removal must lower the baseline in the same change, otherwise the freed
    /// headroom becomes a licence to add a different provider reference later.
    /// </summary>
    [Fact]
    public void ProviderLeakBaseline_HasNoStaleEntries()
    {
        var actual = Scan();
        var stale = new List<string>();

        foreach (var (path, allowed) in ReadBaseline())
        {
            if (!File.Exists(Path.Combine(Repository.Root, path.Replace('/', Path.DirectorySeparatorChar))))
            {
                stale.Add($"{path}: the file no longer exists. Remove the entry.");
                continue;
            }

            var count = actual.TryGetValue(path, out var sites) ? sites.Count : 0;
            if (count < allowed)
                stale.Add(count == 0
                    ? $"{path}: no provider references remain. Remove the entry."
                    : $"{path}: baseline allows {allowed} but only {count} remain. Lower the entry to {count}.");
        }

        stale.ShouldBeEmpty(
            "The #5291 provider-leak baseline is shrink-only: lower it in the change that removes a " +
            "reference. Stale entries:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    /// <summary>
    /// Non-vacuity: the scanner must find provider references in code and strings, and must ignore
    /// comments and the neutral wire-protocol API kinds, or both rules above pass by finding nothing.
    /// </summary>
    [Fact]
    public void Scanner_CountsCodeAndStrings_AndIgnoresCommentsAndWireApiKinds()
    {
        Count("var p = new CopilotModelCatalogContributor();").ShouldBe(1);
        Count("const string Host = \"https://api.githubcopilot.com/mcp\";").ShouldBe(1);
        Count("if (key == \"anthropic\" || key == \"github-models\") { }").ShouldBe(2);
        Count("var url = \"https://models.inference.ai.azure.com\";").ShouldBe(1);
        Count("<span>Sign in to Copilot</span>").ShouldBe(1);

        Count("// Copilot is the canonical provider").ShouldBe(0);
        Count("/// <summary>Anthropic</summary>").ShouldBe(0);
        Count("/* OpenAI */ var x = 1;").ShouldBe(0);
        Count("@* Copilot *@ <div></div>").ShouldBe(0);
        Count("var api = \"openai-completions\"; var b = \"anthropic-messages\";").ShouldBe(0);
        Count("var u = \"https://example.com//not-a-comment\"; // Gemini").ShouldBe(0);
        Count("var api = \"github-copilot-responses\";").ShouldBe(1);

        // A provider package absent from the vendor list is still a concrete provider; a qualified
        // name counts once, and the contract assembly is neutral.
        Count("using BotNexus.Agent.Providers.Acme;").ShouldBe(1);
        Count("var c = new BotNexus.Agent.Providers.Acme.AcmeModelCatalogContributor();").ShouldBe(1);
        Count("using BotNexus.Agent.Providers.Copilot;").ShouldBe(1);
        Count("using BotNexus.Agent.Providers.Core.Registry;").ShouldBe(0);
    }

    /// <summary>
    /// Non-vacuity for host project references: a ProjectReference to a concrete provider package
    /// counts, while Providers.Core, other projects and commented-out references do not.
    /// </summary>
    [Fact]
    public void ProjectScanner_CountsConcreteProviderReferences_AndIgnoresCoreAndComments()
    {
        CountProject("""<ProjectReference Include="..\..\agent\BotNexus.Agent.Providers.Anthropic\BotNexus.Agent.Providers.Anthropic.csproj" />""").ShouldBe(1);
        CountProject("""<ProjectReference Include="../../agent/BotNexus.Agent.Providers.Acme/BotNexus.Agent.Providers.Acme.csproj"></ProjectReference>""").ShouldBe(1);
        CountProject("""
            <ProjectReference Include="..\BotNexus.Agent.Providers.Copilot\BotNexus.Agent.Providers.Copilot.csproj" />
            <ProjectReference Include="..\BotNexus.Agent.Providers.OpenAI\BotNexus.Agent.Providers.OpenAI.csproj" />
            """).ShouldBe(2);

        CountProject("""<ProjectReference Include="..\..\agent\BotNexus.Agent.Providers.Core\BotNexus.Agent.Providers.Core.csproj" />""").ShouldBe(0);
        CountProject("""<ProjectReference Include="..\BotNexus.Gateway\BotNexus.Gateway.csproj" />""").ShouldBe(0);
        CountProject("""<!-- <ProjectReference Include="..\BotNexus.Agent.Providers.Copilot\BotNexus.Agent.Providers.Copilot.csproj" /> -->""").ShouldBe(0);
        CountProject("""<InternalsVisibleTo Include="BotNexus.Agent.Providers.Copilot.Tests" />""").ShouldBe(0);
        CountProject("""<ProjectReference Include="..\..\agent\BotNexus.Agent.Providers.*.Cli\*.csproj" />""").ShouldBe(0);
        CountProject("""<ProjectReference Include="..\..\agent\BotNexus.Agent.Providers.Copilot.Cli\BotNexus.Agent.Providers.Copilot.Cli.csproj" />""").ShouldBe(1);
        CountProject("""<ProjectReference Include="..\..\agent\BotNexus.Agent.Providers.Core.Cli\BotNexus.Agent.Providers.Core.Cli.csproj" />""").ShouldBe(0);
    }

    /// <summary>
    /// The scope excludes exactly the concrete provider packages, including their CLI packages;
    /// Providers.Core and its <c>Core.*</c> contract packages stay in scope.
    /// </summary>
    [Fact]
    public void Scope_ExcludesOnlyConcreteProviderPackages()
    {
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.Copilot/CopilotModelCatalog.cs").ShouldBeTrue();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.OpenAICompat/OpenAICompatProvider.cs").ShouldBeTrue();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.Core/Registry/ModelRegistry.cs").ShouldBeFalse();
        IsProviderPackage("src/agent/BotNexus.Agent.Core/Agent.cs").ShouldBeFalse();
        IsProviderPackage("src/gateway/BotNexus.Gateway.Api/Program.cs").ShouldBeFalse();
        IsProviderPackage("src/extensions/BotNexus.Extensions.WebTools/WebSearchTool.cs").ShouldBeFalse();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.Copilot/BotNexus.Agent.Providers.Copilot.csproj").ShouldBeTrue();
        IsProviderPackage("src/gateway/BotNexus.Cli/BotNexus.Cli.csproj").ShouldBeFalse();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.Copilot.Cli/CopilotDiagnostics.cs").ShouldBeTrue();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.Core.Cli/ProviderSetup.cs").ShouldBeFalse();
        IsProviderPackage("src/agent/BotNexus.Agent.Providers.CoreExtras/Extra.cs").ShouldBeTrue();
    }

    /// <summary>The baseline is sorted and unique so its diff reads as the ratchet moving.</summary>
    [Fact]
    public void ProviderLeakBaseline_IsWellFormedAndSorted()
    {
        var paths = ReadBaseline().Keys.ToArray();
        paths.ShouldBe(paths.OrderBy(path => path, StringComparer.Ordinal).ToArray(), "baseline entries must be sorted by path.");
        paths.Distinct(StringComparer.Ordinal).Count().ShouldBe(paths.Length, "baseline paths must be unique.");
    }

    /// <summary>
    /// Providers.Core is the contract layer every provider builds on; referencing a concrete provider
    /// assembly from it would invert the dependency the contracts exist to provide.
    /// </summary>
    [Fact]
    public void ProvidersCore_ReferencesNoConcreteProviderAssembly()
    {
        var concrete = typeof(IModelCatalogContributor).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? string.Empty)
            .Where(name => name.StartsWith("BotNexus.Agent.Providers.", StringComparison.Ordinal)
                && !string.Equals(name, "BotNexus.Agent.Providers.Core", StringComparison.Ordinal))
            .ToArray();

        concrete.ShouldBeEmpty("BotNexus.Agent.Providers.Core must not reference a concrete provider package (#5291).");

        foreach (var package in new[] { "BotNexus.Agent.Providers.Core", "BotNexus.Agent.Providers.Core.Cli" })
        {
            var projectFile = File.ReadAllText(Repository.Path("src", "agent", package, package + ".csproj"));
            Regex.Matches(projectFile, @"BotNexus\.Agent\.Providers\.(?!Core\b)[\w.]+\.csproj").ShouldBeEmpty(
                $"{package} must not take a ProjectReference on a concrete provider package (#5291).");
        }
    }

    /// <summary>
    /// Gateway startup and the CLI build the model registry through the DI-registered composers,
    /// which enumerate <see cref="IModelCatalogContributor"/>. Naming a provider catalogue or
    /// registration helper at any of these sites would bring back the per-provider edit this
    /// contract removed (#5286).
    /// </summary>
    [Theory]
    [InlineData("src/gateway/BotNexus.Gateway/Models/ProviderCatalogStartupService.cs", "ProviderModelCatalogComposition")]
    [InlineData("src/gateway/BotNexus.Cli/Commands/Provider/ProviderSetupWizard.cs", "ModelCatalogComposer")]
    [InlineData("src/gateway/BotNexus.Gateway/Models/ProviderModelCatalogComposition.cs", "ModelCatalogComposer")]
    [InlineData("src/agent/BotNexus.Agent.Providers.Core/Registry/ModelCatalogComposer.cs", "IEnumerable<IModelCatalogContributor>")]
    public void GatewayComposition_EnumeratesCatalogueContributors_AndNamesNoProviderCatalogue(string relative, string composesThrough)
    {
        var code = StripComments(File.ReadAllText(Path.Combine(Repository.Root, relative)), razor: false);

        code.ShouldContain(composesThrough, customMessage: $"{relative} must compose catalogues through {composesThrough}, which enumerates IModelCatalogContributor from DI.");
        NamedCatalogueTypes(code).ShouldBeEmpty($"{relative} must not name a provider catalogue or registration helper (#5286).");
    }

    /// <summary>Non-vacuity for the composition rule: the legacy shapes it forbids are detected.</summary>
    [Fact]
    public void CompositionScanner_DetectsNamedCatalogues_AndAllowsTheContracts()
    {
        NamedCatalogueTypes("new BuiltInModels().RegisterAll(models);").ShouldNotBeEmpty();
        NamedCatalogueTypes("CopilotInstanceCatalog.Register(models);").ShouldNotBeEmpty();
        NamedCatalogueTypes("new IntegrationMockModels().RegisterAll(models);").ShouldNotBeEmpty();
        NamedCatalogueTypes("GitHubModelsProvider.RegisterModels(models);").ShouldNotBeEmpty();
        NamedCatalogueTypes("var d = new AnthropicModelDiscoveryProvider(http, key, log);").ShouldNotBeEmpty();
        NamedCatalogueTypes("services.AddSingleton<IModelCatalogContributor, OpenAIModelCatalogContributor>();").ShouldNotBeEmpty();

        NamedCatalogueTypes(
            "await sp.GetRequiredService<ProviderModelCatalogComposition>().ComposeAsync(models); " +
            "IEnumerable<IModelDiscoveryProvider> p = composer.ComposeCatalogs(catalog, context);").ShouldBeEmpty();
    }

    private static string[] NamedCatalogueTypes(string code) =>
        Regex.Matches(
                code,
                @"\b\w*(?:ModelCatalog|ModelCatalogContributor|ModelDiscoveryProvider|InstanceCatalog|BuiltInModels)\b" +
                @"|\b\w+(?:Models|Provider)\s*(?:\(\s*\))?\s*\.\s*Register\w*\(")
            .Select(match => match.Value)
            .Where(value => value is not ("IModelCatalogContributor" or "IModelDiscoveryProvider"))
            .ToArray();

    private readonly record struct Site(int Line, string Token);

    // Both ratchet directions need the same whole-tree scan; computing it once halves the cost.
    private static readonly Lazy<IReadOnlyDictionary<string, List<Site>>> ScanResult = new(() => ScanSource(new RepositoryLayout(AppContext.BaseDirectory)));

    private static IReadOnlyDictionary<string, List<Site>> Scan() => ScanResult.Value;

    private static Dictionary<string, List<Site>> ScanSource(RepositoryLayout repository)
    {
        var results = new Dictionary<string, List<Site>>(StringComparer.Ordinal);
        foreach (var absolute in Directory.EnumerateFiles(repository.SourceRoot, "*.*", SearchOption.AllDirectories))
        {
            var razor = absolute.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
            var project = absolute.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                && !absolute.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase);
            if (!razor && !project && !absolute.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(repository.Root, absolute).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
                || IsProviderPackage(relative))
            {
                continue;
            }

            var text = File.ReadAllText(absolute);
            var sites = project ? ProjectSites(text) : Sites(text, razor);
            if (sites.Count > 0)
                results[relative] = sites;
        }

        return results;
    }

    // The package is the path segment after the prefix: "Copilot", "Copilot.Cli", "Core.Cli".
    // Core and its Core.* contract packages are provider-neutral and stay in scope.
    private static bool IsProviderPackage(string relativePath)
    {
        if (!relativePath.StartsWith(ProviderPackagePrefix, StringComparison.Ordinal))
            return false;

        var rest = relativePath.AsSpan(ProviderPackagePrefix.Length);
        var slash = rest.IndexOf('/');
        var package = slash < 0 ? rest : rest[..slash];
        return !(package.Equals(ProviderCorePackage, StringComparison.Ordinal)
            || package.StartsWith(ProviderCorePackage + ".", StringComparison.Ordinal));
    }

    private static int Count(string text) => Sites(text, razor: text.Contains("@*", StringComparison.Ordinal) || text.TrimStart().StartsWith('<')).Count;

    private static int CountProject(string text) => ProjectSites(text).Count;

    private static List<Site> ProjectSites(string text)
    {
        var code = XmlComment.Replace(text, match => new string('\n', match.Value.Count(c => c == '\n')));
        return ProviderProjectReference.Matches(code)
            .Select(match => new Site(1 + code.AsSpan(0, match.Index).Count('\n'), match.Value))
            .ToList();
    }

    private static List<Site> Sites(string text, bool razor)
    {
        var code = NeutralWireApiKind.Replace(StripComments(text, razor), "\"\"");
        var sites = new List<Site>();
        foreach (Match match in ProviderReference.Matches(code))
        {
            var line = 1;
            for (var i = 0; i < match.Index; i++)
            {
                if (code[i] == '\n')
                    line++;
            }

            sites.Add(new Site(line, match.Value));
        }

        return sites;
    }

    /// <summary>
    /// Blanks comments while keeping string literals and line breaks, so a URL such as
    /// <c>https://...</c> inside a string is not mistaken for a comment and reported line numbers
    /// stay accurate. Razor files additionally drop <c>@* *@</c> comments and skip C# character
    /// literals, because apostrophes in markup text are not character literals.
    /// </summary>
    private static string StripComments(string text, bool razor)
    {
        if (razor)
            text = Regex.Replace(text, @"@\*.*?\*@", match => new string('\n', match.Value.Count(c => c == '\n')), RegexOptions.Singleline);

        var output = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (c == '/' && next == '/')
            {
                while (i < text.Length && text[i] != '\n')
                    i++;
                continue;
            }

            if (c == '/' && next == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                output.Append('\n', text.AsSpan(i, end - i).Count('\n'));
                i = end;
                continue;
            }

            if (c == '"')
            {
                var quotes = 0;
                while (i + quotes < text.Length && text[i + quotes] == '"')
                    quotes++;

                if (quotes >= 3)
                {
                    var delimiter = new string('"', quotes);
                    var end = text.IndexOf(delimiter, i + quotes, StringComparison.Ordinal);
                    end = end < 0 ? text.Length : end + quotes;
                    output.Append(text, i, end - i);
                    i = end;
                    continue;
                }

                var verbatim = i > 0 && (text[i - 1] == '@' || (i > 1 && text[i - 1] == '$' && text[i - 2] == '@'));
                output.Append(c);
                i++;
                while (i < text.Length)
                {
                    var s = text[i];
                    output.Append(s);
                    i++;
                    if (!verbatim && s == '\\' && i < text.Length)
                    {
                        output.Append(text[i]);
                        i++;
                    }
                    else if (s == '"')
                    {
                        if (verbatim && i < text.Length && text[i] == '"')
                        {
                            output.Append('"');
                            i++;
                        }
                        else
                        {
                            break;
                        }
                    }
                    else if (s == '\n' && !verbatim)
                    {
                        break;
                    }
                }

                continue;
            }

            if (!razor && c == '\'')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '\'' && text[end] != '\n')
                    end += text[end] == '\\' ? 2 : 1;
                end = Math.Min(text.Length, end + 1);
                output.Append(text, i, end - i);
                i = end;
                continue;
            }

            output.Append(c);
            i++;
        }

        return output.ToString();
    }

    private static Dictionary<string, int> ReadBaseline()
    {
        var path = Path.Combine(AppContext.BaseDirectory, BaselineFileName);
        File.Exists(path).ShouldBeTrue($"The #5291 baseline '{BaselineFileName}' must be copied to the test output directory.");

        var order = new List<KeyValuePair<string, int>>();
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var parts = line.Split('|');
            parts.Length.ShouldBe(2, $"Malformed baseline line: '{raw}'. Expected 'relative/path.cs|count'.");
            order.Add(new(parts[0].Trim(), int.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)));
        }

        var baseline = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, value) in order)
            baseline.TryAdd(key, value);

        order.Count.ShouldBe(baseline.Count, "baseline paths must be unique.");
        return baseline;
    }
}
