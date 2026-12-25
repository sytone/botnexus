namespace BotNexus.Cron.Tests;

/// <summary>
/// Prevents the three ambient-home fixtures from racing each other's reads and restores (#4817).
/// Collection definitions are assembly-local, so a fence in another test project cannot help.
/// The same check for <c>CronStoreRootPathTests</c> lives in BotNexus.Cron.Integration.Tests.
/// </summary>
public sealed class BotNexusHomeIsolationTests
{
    [Theory]
    [InlineData(typeof(CronOptionsPromptTemplateResolverTests))]
    [InlineData(typeof(MemoryDreamingWorkspacePathTests))]
    public void HomeMutatingTestClass_JoinsTheSharedNonparallelCollection(Type testClass)
        => BotNexusHomeCollection.AssertJoinsSharedNonparallelCollection(testClass);
}
