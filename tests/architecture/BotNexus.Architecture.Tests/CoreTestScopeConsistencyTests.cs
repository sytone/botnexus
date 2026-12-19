using System.Text.RegularExpressions;

namespace BotNexus.Architecture.Tests;

/// <summary>
/// The CI core scope has exactly one definition: <c>scripts/repo/test/test-library/Invoke-CiCore.ps1</c>,
/// reached only through <c>Invoke-Tests.ps1 -Scope ci-core</c>. A second hand-written filter is how
/// the push job once drifted to also skip BotNexus.Integration.* and BotNexus.Conversation.*, so
/// those projects never ran in CI while the job reported green. These facts fail the build instead.
/// </summary>
public class CoreTestScopeConsistencyTests : ArchitectureTest
{
    private const string CoreFilter =
        "FullyQualifiedName!~BotNexus.Integration.E2E&FullyQualifiedName!~BotNexus.E2E";

    private string CiCorePath =>
        Repository.Path("scripts", "repo", "test", "test-library", "Invoke-CiCore.ps1");

    private string WorkflowPath =>
        Repository.Path(".github", "workflows", "ci-build-test.yml");

    [Fact]
    public void CiCore_OwnsTheCanonicalCoreFilter()
    {
        File.Exists(CiCorePath).ShouldBeTrue($"Expected the CI core runner at {CiCorePath}.");
        File.ReadAllText(CiCorePath).ShouldContain(CoreFilter,
            customMessage: "Invoke-CiCore.ps1 is the single definition of the CI core scope.");
    }

    [Fact]
    public void CiWorkflow_RunsCoreOnlyThroughTheFacade()
    {
        var text = File.ReadAllText(WorkflowPath);

        Regex.Matches(text, @"Invoke-Tests\.ps1 -Scope ci-core").Count.ShouldBeGreaterThanOrEqualTo(2,
            "Both the pull-request and push jobs must run CORE through Invoke-Tests.ps1 -Scope ci-core.");
        text.ShouldNotContain("FullyQualifiedName",
            customMessage: "The workflow must not restate the core filter; Invoke-CiCore.ps1 owns it.");
    }

    [Fact]
    public void CiCore_ExcludesOnlyE2EProjects()
    {
        var exclusions = Regex.Matches(File.ReadAllText(CiCorePath), @"FullyQualifiedName!~(?<target>[A-Za-z0-9_.]+)")
            .Select(m => m.Groups["target"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        exclusions.ShouldNotBeEmpty();
        exclusions.Where(e => !e.Contains("E2E", StringComparison.Ordinal)).ShouldBeEmpty(
            "Only E2E/browser projects may be excluded from CORE; they are quarantined because a fixture " +
            "crash reported 265 of 280 tests NotExecuted while the run still exited 0.");
    }
}