using System.Text.RegularExpressions;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// The core scope has exactly one definition: the <c>core</c> folder list in <c>tests/dirs.proj</c>.
/// Local <c>Invoke-Tests.ps1 -Scope core</c> and CI's <c>-Scope ci-core</c> both select it through
/// <c>BotNexusTestScope=core</c>. A second, name-based filter is how CI once ran scenarios while local
/// core did not, and how the push job drifted to skip whole projects while reporting green.
/// </summary>
public class CoreTestScopeConsistencyTests : ArchitectureTest
{
    private static readonly string[] CoreFolders = ["unit", "integration", "architecture", "scenarios"];

    private string CiCorePath =>
        Repository.Path("scripts", "repo", "test", "test-library", "Invoke-CiCore.ps1");

    private string WorkflowPath =>
        Repository.Path(".github", "workflows", "ci-build-test.yml");

    private string TraversalPath => Repository.Path("tests", "dirs.proj");

    [Fact]
    public void Traversal_CoreScopeCoversEveryNonBrowserCategory()
    {
        var match = Regex.Match(File.ReadAllText(TraversalPath),
            @"'\$\(BotNexusTestScope\)' == 'core'"">(?<globs>[^<]+)<");
        match.Success.ShouldBeTrue("tests/dirs.proj must define the core scope.");

        var folders = match.Groups["globs"].Value.Split(';')
            .Select(glob => glob.Split('\\', '/')[0])
            .Order(StringComparer.Ordinal)
            .ToArray();
        folders.ShouldBe(CoreFolders.Order(StringComparer.Ordinal).ToArray(),
            "Core must run every category except the quarantined e2e and browser suites.");
    }

    [Fact]
    public void CiCore_SelectsTheTraversalCoreScope()
    {
        var text = File.ReadAllText(CiCorePath);
        text.ShouldContain("-p:BotNexusTestScope=core",
            customMessage: "CI core must select tests through the tests/dirs.proj core scope.");
        text.ShouldNotContain("FullyQualifiedName",
            customMessage: "CI core must not restate the scope as a test-name filter.");
    }

    [Fact]
    public void CiWorkflow_RunsCoreOnlyThroughTheFacade()
    {
        var text = File.ReadAllText(WorkflowPath);

        Regex.Matches(text, @"Invoke-Tests\.ps1 -Scope ci-core").Count.ShouldBeGreaterThanOrEqualTo(2,
            "Both the pull-request and push jobs must run CORE through Invoke-Tests.ps1 -Scope ci-core.");
        text.ShouldNotContain("FullyQualifiedName",
            customMessage: "The workflow must not restate the core scope as a filter.");
    }
}
